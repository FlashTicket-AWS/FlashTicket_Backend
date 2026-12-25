# Order Service — tiếp quản phần BE2

Theo yêu cầu của Thái, tiếp tục implementation Order trong nhánh `thai`, không
đợi Khôi. Không sửa nhánh `khoi`, không merge `dev`, không dùng credential của
Khôi. Phần đang triển khai thuộc ORDER-01/02/04/05/06/10/11; không coi toàn bộ
24 task Order đã hoàn thành.

## Code dùng cho ứng dụng

- C# .NET 10 Lambda và SAM riêng trong `order-service/`.
- `POST /orders`: nhận **chỉ holdId**, lấy hold từ Seat REST API HTTPS, kiểm tra
  owner/status/deadline/ghế/giá; lưu snapshot server thành đơn PENDING.
- `GET /orders/{orderId}`: đọc nhất quán từ DynamoDB, chỉ đúng owner xem được.
- `GET /orders`: Query GSI ByOwner, phân trang theo user đã xác thực; không Scan
  toàn bộ đơn và không nhận userId từ request.
- Hai item `ORDER` và `HOLD_CLAIM` ghi trong cùng TransactWriteItems. Mỗi hold
  chỉ tạo một order trong Order database này. Retry cùng hold trả order cũ với
  200; tạo mới trả 201 và Location. Claim không TTL để tránh tạo lại đơn cũ.
- Runtime chỉ có DynamoDB store + HTTP Seat client. Không có RAM store hoặc
  hold/giá mẫu dự phòng. Các stub chỉ nằm trong project kiểm tra.

## Điểm chưa được coi là tích hợp xong

1. API Order và Seat đều chưa deploy được do lỗi quyền Lambda đã ghi nhận.
   Chưa có Cognito token/URL Seat/CloudFront thật để nghiệm thu end-to-end.
2. Order tạo snapshot của một hold còn hạn tại lúc gọi Seat; **chưa bind hoặc
   gia hạn hold ở Seat**. Giữ ghế có thể kết thúc giữa HTTP read và ghi Order.
   PENDING không chứng minh ghế vẫn còn giữ; deadline gốc không thay đổi.
3. Unique claim chỉ bảo vệ một Order database. Chưa phải cơ chế bind toàn cục
   ở Seat khi có nhiều môi trường/account Order. Chưa được mở payment trước khi
   có bind/Confirm Sale/recovery được thống nhất và kiểm thử race hết hạn.
4. Chưa có `/pay`, Step Functions, PAID/SOLD, QR/S3, SES/email, OrderPaid/Failed,
   HoldExpired consumer, voucher, cancel/refund hoặc check-in. Route chưa làm
   trả 404, không trả kết quả thành công giả.
5. Đơn PENDING giữ nguyên trạng thái lưu trữ; chưa có consumer đổi EXPIRED.
   Client phải hiển thị expiresAt và không suy ra hold còn hiệu lực từ PENDING.

## Database

`OrdersTable`: PK `orderId` (S), PAY_PER_REQUEST, GSI `ByOwner`:
PK `userId` (S), SK `createdOrderKey` (UTC createdAt + orderId), Projection ALL.

| Item | Nội dung |
| --- | --- |
| `ord_<uuid>` | itemType ORDER, holdId, eventId, userId, seatIds, totalPrice VND nguyên, currency, status, createdAt, expiresAt, createdOrderKey |
| `HOLD#<holdId>` | itemType HOLD_CLAIM, targetOrderId; không có GSI keys nên không lẫn vào danh sách user |

Không TTL cho order/claim. Template dùng Retain khi xóa stack/thay bảng; xóa
stack không đồng nghĩa dữ liệu tài chính bị xóa. Cần backup/review và hành động
xóa bảng có chủ đích nếu thực sự ngừng môi trường.

GSI là eventual consistency: POST response/GET theo ID là nguồn đọc ngay sau
tạo, danh sách có thể xuất hiện chậm. nextToken chỉ là vị trí phân trang, không
phải quyền truy cập; cursor có owner khác bị từ chối trước khi gọi DynamoDB.
[AWS GSI consistency](https://docs.aws.amazon.com/amazondynamodb/latest/developerguide/GSI.html).

## Auth và Seat client

API Gateway Cognito authorizer dùng cùng pool/app client với Seat của Minh.
Handler chỉ tin claims từ authorizer, yêu cầu `sub`, `token_use=id`, `aud` đúng
app client. Không parse JWT tự phát hoặc nhận X-User-Id trong runtime.

Để dùng S5 hiện có, Order chuyển tiếp ID token của buyer **chỉ trong request
GET tới Seat API cấu hình cố định**. Không lưu token vào database, event hoặc
log, không nhận URL Seat từ buyer, không theo redirect và không gửi cookie.
Đây là delegation theo danh tính buyer để dùng S5, không phải internal IAM
contract hay giải pháp bind/Confirm Sale đã được duyệt. Cả nhóm cần review
delegation và kiểm thử cùng Cognito trước khi tích hợp.

Timeout upstream 5 giây; giới hạn response 16 KiB. Seat 404 → HOLD_NOT_FOUND;
401/403 → SEAT_AUTH_UNAVAILABLE; timeout/5xx/redirect → SEAT_UNAVAILABLE.
Không ghi order nếu Seat xác thực/đọc hold lỗi.
[AWS Cognito REST authorizer](https://docs.aws.amazon.com/apigateway/latest/developerguide/apigateway-enable-cognito-user-pool.html).

Role Order chỉ GetItem và transactional PutItem trên Orders, Query ByOwner,
ghi log của function. Không có quyền bảng Seat, DeleteItem, Scan, thanh toán,
S3 hoặc SES. Log giữ 7 ngày, CORS đúng một origin.

## Build và kiểm tra

```powershell
dotnet run --project order-service/tests/OrderService.Checks
sam validate --lint --template-file order-service/infra/data.yaml --region ap-south-1
sam validate --lint --template-file order-service/infra/template.yaml --region ap-south-1
sam build --template-file order-service/infra/template.yaml --build-dir .aws-sam/order-build
```

8 nhóm kiểm tra local: canonical price/owner, retry/ownership, invalid hold,
authorizer/payload, HTTP/CORS/Location, HTTP adapter, transaction uniqueness và
owner pagination. Đây là kiểm tra dùng test doubles, **không phải** bằng chứng
đã tạo đơn qua Seat/Cognito thật hay load test DynamoDB thật.

## Triển khai

Data template độc lập, không cần Lambda và không seed đơn mẫu:

```powershell
pwsh -File order-service/scripts/deploy-data.ps1 -ExpectedAccountId 343777948762
```

Thái hiện tiếp quản Order trong account của mình, Mumbai. Giữ tách biệt các
stack và quyền của Seat/Order. Không truy cập account của Khôi. Kết quả deploy
thực tế xem [order-data-deployment.json](evidence/order-data-deployment.json).

**Lần triển khai này chưa thành công:** CloudFormation tạo OrdersTable báo
`The security token included in the request is invalid`, stack ROLLBACK_COMPLETE.
STS và ListTables trực tiếp vẫn đọc được; chưa xác định nguyên nhân. Chưa có
bảng Orders được tạo. Chưa chạy bộ test ghi DynamoDB thật. Không coi build/test
local là bằng chứng đã mở được dữ liệu Order trên AWS.

Sau khi kiểm tra/làm mới phiên `aws login --profile flashticket-seat`, script
có `-RemoveFailedStack` để bỏ metadata stack lỗi **chỉ khi không liệt kê bất kỳ
physical resource nào**. Nếu vẫn lỗi, bổ sung case Support; không đổi gói hoặc
thêm quyền rộng để đoán cách sửa. Không tự retry liên tục.

Runner kiểm tra Order database thật đã build, nhưng CHƯA CHẠY:

```powershell
# Lấy tên bảng thực từ outputs sau khi deploy thành công.
dotnet run --project order-service/tests/OrderService.DynamoChecks -- `
  --allow-test-writes --account 343777948762 --profile flashticket-seat `
  --table $ordersTable --report .aws-sam/order-dynamo-checks.json
```

Runner chỉ kiểm tra adapter lưu trữ, tạo fixture tạm có run ID rồi dọn bằng
conditional delete; không gọi Seat, không chạm ba bảng Seat và không tạo đơn
người dùng trong runtime. Kiểm tra 24 transaction đồng thời, canonical read,
GSI pagination và owner cursor. Khi bị dừng, dùng cùng report path và thêm
`--mode cleanup` để đọc state đã lưu trong `.aws-sam/`. Chưa có kết quả Pass AWS.

Chỉ sau khi Lambda được mở và có **Seat API thật + thông số Minh** mới deploy:

```powershell
# Điền các biến từ cấu hình thật; không commit token hoặc credential.
sam deploy --template-file .aws-sam/order-build/template.yaml `
  --stack-name flashticket-order-dev --resolve-s3 --capabilities CAPABILITY_IAM `
  --parameter-overrides DataStackName=flashticket-order-data-dev Stage=dev `
    "CognitoUserPoolArn=$poolArn" "CognitoAppClientId=$appClientId" `
    "CloudFrontOrigin=$frontendOrigin" "SeatApiBaseUrl=$seatApiUrl" `
  --profile flashticket-seat --region ap-south-1
```

Không deploy API với URL placeholder hoặc một Seat mock. Không cần nâng Paid
Plan chỉ để build code; quyền Lambda vẫn phải được AWS xử lý riêng.

## Thứ tự tiếp tục của BE2

1. Nghiệm thu O1/O3/O4 với token thật và hold thật, kiểm tra giá/ownership/retry.
2. Hoàn thiện và duyệt bind/Confirm Sale/recovery giữa hai service; kiểm thử
   timeout, payment sát hạn, xử lý trùng trước khi mở endpoint thanh toán.
3. ORDER-07/08/09: payment idempotency + Step Functions theo đồ án. Payment
   giả lập là yêu cầu gốc, không phải cổng thanh toán thật; cần phân biệt rõ.
4. Chỉ sau SOLD được xác nhận mới phát vé QR private S3 và gửi SES; email retry
   độc lập không rollback PAID. Thêm event outbox/retry và cross-account khi cần.
5. P1 làm sau MVP; không tự đánh dấu task AWS hoàn thành từ test local.
