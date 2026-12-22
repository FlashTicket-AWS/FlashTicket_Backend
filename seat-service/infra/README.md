# SEAT-01–04 — AWS foundation

Bám [Project Overview](https://docs.google.com/document/d/15-OYCWVdJzZxp5ctxey5_kgHh6BdCqik6pKqjw7Wnq0/edit).
Chỉ chuẩn bị template/code; chưa tạo tài nguyên, chưa đăng nhập hay deploy AWS.

## Thành phần

- Events/Seats/Holds on-demand; Seats có stream để chuẩn bị SEAT-13.
- Lambda .NET 10 đọc DynamoDB; không dùng store RAM hoặc header X-User-Id.
- REST API Gateway: chỉ S1 GET events, S2 event detail, S3 seats.
- Cognito authorizer dùng User Pool của Minh, Lambda yêu cầu ID token đúng App Client.
- CORS chỉ nhận CloudFront origin chính xác, không có wildcard.
- Lambda chỉ có quyền đọc Events/Seats và ghi log. Không có quyền ghi hold.
- Log retention 7 ngày, reserved concurrency 2, API throttle 5 requests/s, burst 10.
  Đây là cấu hình dev, không phải giới hạn chi phí hay cấu hình load test.
- Không tạo Cognito, EC2, NAT Gateway, RDS, WAF hoặc tài nguyên bên Order/FE.

## Cần có trước khi deploy

1. Tài khoản được gỡ hạn chế và có quyền CloudFormation/Lambda/IAM/DynamoDB/API Gateway.
2. Từ Minh: User Pool ARN, App Client ID, CloudFront origin không có dấu `/` cuối.
3. Nhóm review schema/counter/recovery trong `../../docs/seat-database.md`.
4. Xác nhận profile AWS trỏ đúng tài khoản Thái, region Singapore.
5. Kiểm tra quota: reserved concurrency cần để lại phần unreserved tối thiểu
   theo quota Lambda của tài khoản. Nếu deployment báo lỗi quota, kiểm tra quota
   và điều chỉnh concurrency; không tự chuyển Paid Plan để thử.

## Kiểm tra local không tạo tài nguyên

Từ root repo, dùng .NET 10 SDK và AWS SAM CLI hỗ trợ dotnet10:

```powershell
dotnet build seat-service/src/SeatService.Lambda
dotnet run --project seat-service/tests/SeatService.Lambda.Checks
sam validate --lint --template-file seat-service/infra/template.yaml --region ap-southeast-1
sam build --template-file seat-service/infra/template.yaml
```

Lambda checks dùng fake authorizer context và fake DynamoDB client, không xác
minh chữ ký token hoặc gọi database thật. Cognito authorizer trên AWS làm bước
verify token. SAM local invoke không thực thi Cognito authorizer nên không dùng
nó làm bằng chứng auth trên AWS.

## Deploy sau khi tài khoản sẵn sàng

Các lệnh dưới đây chỉ là hướng dẫn, chưa được thực thi. Deploy tạo tài nguyên
có thể tiêu credit/phát sinh phí; kiểm tra billing và dọn sau test.

```powershell
aws login --profile flashticket-seat
aws sts get-caller-identity --profile flashticket-seat
sam deploy --guided --template-file .aws-sam/build/template.yaml --profile flashticket-seat --region ap-southeast-1
```

Chọn stack `flashticket-seat-dev`, Stage=dev, Owner=thai, nhập ba tham số từ Minh.
Nếu lưu cấu hình SAM, kiểm tra nội dung trước commit; không lưu credential.

Output stack có tên ba bảng và ApiBaseUrl. Seed (chủ động tạo dữ liệu):

```powershell
pwsh -File seat-service/scripts/seed.ps1 -EventsTable '<output EventsTableName>' -SeatsTable '<output SeatsTableName>' -AwsProfile flashticket-seat
```

Seed dùng conditional put, bỏ qua item đã tồn tại; không reset ghế HELD/SOLD.
Giá sample 250.000 VND, 20 ghế A01–A20. Có thể dùng `-EndpointUrl` với DynamoDB
Local khi đã cài emulator và tạo bảng local. Script không tự tạo bảng hay credentials.

## Nghiệm thu AWS còn chờ

- Không token / access token / token App Client khác bị từ chối; ID token hợp lệ
  của Minh đọc được S1–S3. Kiểm tra expiry, issuer và quyền trên AWS thật.
- Origin CloudFront đúng đọc được; preflight không yêu cầu đăng nhập.
- Theo `nextToken` đến null, không kết luận hết ghế vì một trang rỗng.
- Bảng seed đúng schema, restart Lambda không mất dữ liệu.
- Không có mutation API trên AWS; S4–S6 chờ transaction implementation.

## Dọn tài nguyên

Khi đã chủ động deploy và không cần dùng nữa:

```powershell
sam delete --stack-name flashticket-seat-dev --profile flashticket-seat --region ap-southeast-1
```

Template dev không bật retention cho bảng: xóa stack sẽ xóa dữ liệu. Kiểm tra
đúng stack/account và sao lưu dữ liệu cần giữ trước khi xác nhận xóa.
