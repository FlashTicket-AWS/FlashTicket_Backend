using System.Text.Json;
using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime.CredentialManagement;
using Amazon.SecurityToken;
using Amazon.SecurityToken.Model;
using OrderService.Lambda;

if (!args.Contains("--allow-test-writes")) throw new ArgumentException("Explicit --allow-test-writes required.");
var opts = new Dictionary<string,string>();
for (var i=0;i<args.Length;i++) { if(args[i]=="--allow-test-writes") continue; var key=args[i]; if(++i>=args.Length) throw new ArgumentException("Missing value."); opts.Add(key,args[i]); }
string Required(string name) => opts.GetValueOrDefault(name) ?? throw new ArgumentException("Missing " + name);
var account=Required("--account"); var table=Required("--table"); var reportPath=Required("--report");
var statePath=reportPath+".fixture.json"; var cleanupOnly=opts.GetValueOrDefault("--mode")=="cleanup";
var json=new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented=true };
var profiles=new CredentialProfileStoreChain();
if(!profiles.TryGetAWSCredentials(Required("--profile"),out var credentials)) throw new InvalidOperationException("Run aws login first.");
using var sts=new AmazonSecurityTokenServiceClient(credentials,RegionEndpoint.APSouth1);
if((await sts.GetCallerIdentityAsync(new GetCallerIdentityRequest())).Account!=account) throw new InvalidOperationException("Wrong account.");
using var db=new AmazonDynamoDBClient(credentials,RegionEndpoint.APSouth1);
var description=(await db.DescribeTableAsync(table)).Table;
if(description.TableArn!=$"arn:aws:dynamodb:ap-south-1:{account}:table/{table}" || !table.StartsWith("flashticket-order-data-",StringComparison.Ordinal) ||
    description.GlobalSecondaryIndexes?.SingleOrDefault(i=>i.IndexName=="ByOwner")?.IndexStatus!="ACTIVE") throw new InvalidOperationException("Wrong table or index not ready.");
var runId=Guid.NewGuid().ToString("N");
var state=cleanupOnly ? JsonSerializer.Deserialize<Fixture>(await File.ReadAllTextAsync(statePath),json)!
    : new Fixture(runId,account,table,"order-check-"+runId,Enumerable.Range(0,26).Select(_=>"ord_"+Guid.NewGuid().ToString("N")).ToArray());
if(state.Account!=account || state.Table!=table || state.UserId!="order-check-"+state.RunId || state.OrderIds.Length!=26 ||
    !Guid.TryParseExact(state.RunId,"N",out _) || state.OrderIds.Any(id=>id.Length!=36 || !id.StartsWith("ord_",StringComparison.Ordinal)))
    throw new InvalidOperationException("Fixture scope mismatch.");
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
if(!cleanupOnly) await File.WriteAllTextAsync(statePath,JsonSerializer.Serialize(state,json));
var store=new DynamoDbOrders(db,table); var checks=new List<string>(); string? failure=null; var cleaned=false;
var holdPrefix="hold_ordercheck_"+state.RunId;
try
{
    if(!cleanupOnly)
    {
        var now=DateTimeOffset.UtcNow;
        OrderItem Candidate(int i,int hold) => new(state.OrderIds[i],holdPrefix+"_"+hold,"evt_ordercheck_"+state.RunId,state.UserId,["TEST_ONLY"],1,"VND","PENDING",now,now.AddMinutes(10));
        // Adapter-only fixtures: these never call Seat or represent actual buyers/reservations.
        var race=await Task.WhenAll(Enumerable.Range(0,24).Select(i=>store.Create(Candidate(i,0))));
        Assert(race.Count(r=>r.Created)==1 && race.Select(r=>r.Order.OrderId).Distinct().Count()==1,"Concurrent requests produced multiple orders.");
        checks.Add("24 concurrent DynamoDB transactions: exactly one created order, all retries resolve to it");
        var winner=race[0].Order;
        Assert((await store.FindByHold(winner.HoldId))?.OrderId==winner.OrderId && (await store.Get(winner.OrderId))?.UserId==state.UserId,"Canonical reads failed.");
        checks.Add("Consistent readback resolves order and retained hold claim");
        await store.Create(Candidate(24,1)); await store.Create(Candidate(25,2));
        var visible=false;
        for(var retry=0;retry<20;retry++) { if((await store.List(state.UserId,100,null)).Orders.Count==3){visible=true;break;} await Task.Delay(500); }
        Assert(visible,"GSI did not converge during test.");
        var ids=new HashSet<string>(); string? cursor=null; string? firstCursor=null;
        for(var page=0;page<6;page++)
        {
            var result=await store.List(state.UserId,1,cursor);
            foreach(var order in result.Orders) Assert(order.UserId==state.UserId && ids.Add(order.OrderId),"Duplicate or foreign order in pagination.");
            cursor=result.NextToken; firstCursor??=cursor; if(cursor is null) break;
        }
        Assert(ids.Count==3 && cursor is null,"Pagination dropped orders or did not terminate.");
        Assert((await store.List("other-"+state.RunId,10,null)).Orders.Count==0,"Foreign owner listing leaked an order.");
        try { await store.List("other-"+state.RunId,10,firstCursor); throw new InvalidOperationException("Foreign cursor accepted."); }
        catch(OrderException ex) when(ex.StatusCode==400) { }
        checks.Add("Real GSI pagination returns three own orders without claims, duplicates or foreign-owner access");
    }
}
catch(Exception ex) { failure=ex.GetType().Name+": "+ex.Message; }
finally
{
    try
    {
        // Enumerate only pre-recorded candidates; never Scan/delete a whole table.
        foreach(var id in state.OrderIds)
        {
            var row=(await db.GetItemAsync(new GetItemRequest { TableName=table,ConsistentRead=true,Key=new(){["orderId"]=S(id)} })).Item;
            if(row is null || row.Count==0) continue;
            Assert(row["userId"].S==state.UserId && row["holdId"].S.StartsWith(holdPrefix+"_",StringComparison.Ordinal),"Fixture ownership mismatch; not deleted.");
            await db.DeleteItemAsync(new DeleteItemRequest { TableName=table,Key=new(){["orderId"]=S(id)},
                ConditionExpression="userId = :user AND holdId = :hold",ExpressionAttributeValues=new(){[":user"]=S(state.UserId),[":hold"]=row["holdId"]} });
        }
        foreach(var hold in Enumerable.Range(0,3).Select(i=>holdPrefix+"_"+i))
        {
            var key=new Dictionary<string,AttributeValue>{["orderId"]=S("HOLD#"+hold)};
            var row=(await db.GetItemAsync(new GetItemRequest { TableName=table,ConsistentRead=true,Key=key })).Item;
            if(row is null || row.Count==0) continue;
            Assert(state.OrderIds.Contains(row["targetOrderId"].S),"Claim target not owned by this test.");
            await db.DeleteItemAsync(new DeleteItemRequest { TableName=table,Key=key,ConditionExpression="targetOrderId = :order",
                ExpressionAttributeValues=new(){[":order"]=row["targetOrderId"]} });
        }
        foreach(var id in state.OrderIds.Concat(Enumerable.Range(0,3).Select(i=>"HOLD#"+holdPrefix+"_"+i)))
        {
            var row=(await db.GetItemAsync(new GetItemRequest { TableName=table,ConsistentRead=true,Key=new(){["orderId"]=S(id)} })).Item;
            Assert(row is null || row.Count==0,"Fixture cleanup readback failed.");
        }
        cleaned=true;
    }
    catch(Exception ex) { failure=(failure is null ? "" : failure+"; ")+"Cleanup: "+ex.Message; }
    await File.WriteAllTextAsync(reportPath,JsonSerializer.Serialize(new { accountId=account,region="ap-south-1",table,runId=state.RunId,
        adapterOnly=true,seatApiTested=false,cognitoTested=false,apiDeployed=false,temporaryTestFixtures=true,concurrentRequests=24,
        cleanupSucceeded=cleaned,checks,failure,passed=failure is null && cleaned && checks.Count==3 },json));
}
foreach(var check in checks) Console.WriteLine("PASS "+check);
Console.WriteLine("Fixture cleanup="+cleaned);
if(failure is not null) throw new InvalidOperationException(failure);
return 0;
static AttributeValue S(string text)=>new(){S=text};
static void Assert(bool value,string message) { if(!value) throw new InvalidOperationException(message); }
sealed record Fixture(string RunId,string Account,string Table,string UserId,string[] OrderIds);
