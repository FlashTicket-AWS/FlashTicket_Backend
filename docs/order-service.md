# Order Service — phần BE2 do Thái tiếp quản

Code nằm trên nhánh `thai`. Không sửa nhánh `khoi`, không dùng account của Khôi.
Bằng chứng chạy thật: [order-e2e-aws.json](evidence/order-e2e-aws.json).

## Đang chạy trên AWS (account 343777948762, ap-south-1)

| Stack | Nội dung |
| --- | --- |
| `flashticket-order-data-dev` | `OrdersTable` (+GSI ByOwner), `TicketsTable`, bucket vé private (SSE, chặn public, chỉ TLS). Retain + PITR |
| `flashticket-order-workflow-dev` | Payment workflow (Standard), HoldExpired consumer (Express), rule + DLQ |
| `flashticket-seat-integration-dev` | Phía Seat: bus, get/bind/confirm/release, Scheduler, Pipes (xem [contract](../contracts/events-and-internal.md)) |

Không có Lambda trong ba stack này. Chúng chạy được dù account đang bị chặn compute.

## Luồng mua vé đã nghiệm thu bằng dữ liệu thật

1. **O1 `POST /orders`** (ORDER-05/06): Order gọi `seat-get-hold` qua IAM với `userId` từ Cognito.
   Seat kiểm tra chủ hold. Order kiểm tra trạng thái, hạn, ghế và giá, rồi ghi `ORDER` + `HOLD#claim` trong một transaction.
2. **O2 `POST /orders/{id}/pay`** (ORDER-07/08): bắt buộc có `Idempotency-Key`. Request chuyển
   `PENDING→PROCESSING` có điều kiện và lưu key/method, rồi `StartExecution` với tên là `orderId`.
   Từ chối nếu hold còn dưới 30 giây.
3. **Payment workflow** (ORDER-09): bind hold → thanh toán giả lập → Confirm Sale → `PAID`.
   Nếu bị từ chối thì nhả đúng hold đã bound, chuyển `FAILED`, ghi `NOT_CHARGED`.
   Nếu Seat không trả lời sau retry: execution lỗi `SaleConfirmationUnresolved`, order vẫn
   `PROCESSING` và hold vẫn bound. Khi đó redrive execution, không hoàn tiền hoặc nhả ghế vội.
4. **Vé** (ORDER-12): mỗi ghế một `ticketId = tkt_<order>_<seat>` (put có điều kiện, nên idempotent).
   `qrCode` ngẫu nhiên 256 bit. Tài liệu vé JSON được lưu ở `s3://<bucket>/tickets/<event>/<order>/<ticket>.json`.
5. **Email** (ORDER-13): gửi bằng SES nếu có sender đã verify và email đã xác minh trong token.
   Lỗi email chỉ ghi `emailStatus=FAILED`, không đổi PAID và không mất vé.
6. **Event** (ORDER-14): `OrderPaid`/`OrderFailed` lên bus `flashticket-events-dev`.
7. **HoldExpired** (ORDER-15): rule → consumer chỉ đổi `PENDING→EXPIRED` cho đúng hold.
   Event trùng hoặc đến muộn là no-op; không bao giờ rollback PAID/FAILED.

## Những phần chưa chạy được và lý do

| Phần | Lý do | Khi được mở |
| --- | --- | --- |
| API Gateway + Lambda của Order và Seat | Account bị AWS chặn: Lambda 403, ECS `BlockedException`, EC2 "account is currently blocked and not recognized as a valid account" | Deploy `order-service/infra/template.yaml` và `seat-service/infra/template.yaml` như cũ |
| Cognito authorizer | Chưa có User Pool ARN/App Client ID của Minh; account Thái không có user pool | Nhận thông số từ Minh |
| Email thật | SES đang ở sandbox, chưa có sender được verify | `deploy-workflow.ps1 -SenderEmail <email>` rồi bấm link xác minh |
| QR dạng ảnh | Không có compute để render ảnh; đã có `qrContent` để client render | Có thể thêm bước Lambda khi được mở |
| P1: ORDER-16..22 | Theo quy tắc nhóm, P1 làm sau khi MVP qua nghiệm thu chung | — |

Do đó, trong E2E, code handler O1/O2 (lớp `Orders`) chạy trên máy local và gọi đúng các dịch vụ AWS mà Lambda sẽ gọi.
Mọi bản ghi, execution, schedule và event đều thật.
Identity buyer là chuỗi test `e2e-<run>-x`, không phải Cognito `sub`.

## Kiểm tra

```powershell
dotnet run --project order-service/tests/OrderService.Checks          # 10 kiểm tra logic local
# AWS thật, tạo event fixture riêng rồi dọn; --with-expiry chờ Scheduler ~12 phút; --keep giữ dữ liệu để xem trên Console
dotnet run --project order-service/tests/OrderService.E2E -- --allow-aws-writes --account 343777948762 --with-expiry
dotnet run --project order-service/tests/OrderService.DynamoChecks -- --allow-test-writes --account 343777948762 `
  --profile flashticket-seat --table <OrdersTableName> --report .aws-sam/order-dynamo-checks.json
```

## Triển khai lại từ đầu

```powershell
pwsh -File infra/cfn-deploy-role.ps1 -ExpectedAccountId 343777948762         # một lần
pwsh -File order-service/scripts/deploy-data.ps1 -ExpectedAccountId 343777948762
pwsh -File seat-service/scripts/deploy-integration.ps1 -ExpectedAccountId 343777948762
pwsh -File order-service/scripts/deploy-workflow.ps1 -ExpectedAccountId 343777948762 [-SenderEmail you@example.com]
```

Không có `pwsh` thì dùng `powershell.exe -ExecutionPolicy Bypass -File ...`. Mọi stack đều deploy qua
`infra/deploy-stack.ps1` với service role `flashticket-cfn-deploy`, vì CloudFormation từ chối
token `aws login` được chuyển tiếp. Role chỉ quản lý tài nguyên có tiền tố `flashticket-`.

API (khi Lambda được mở và đã có thông số của Minh):

```powershell
sam build --template-file order-service/infra/template.yaml --build-dir .aws-sam/order-build
sam deploy --template-file .aws-sam/order-build/template.yaml --stack-name flashticket-order-dev `
  --role-arn arn:aws:iam::343777948762:role/deploy/flashticket-cfn-deploy --resolve-s3 --capabilities CAPABILITY_IAM `
  --parameter-overrides "CognitoUserPoolArn=$poolArn" "CognitoAppClientId=$appClientId" "CloudFrontOrigin=$frontendOrigin" `
  --profile flashticket-seat --region ap-south-1
```

## Database

`OrdersTable` PK `orderId`, GSI `ByOwner` (`userId`, `createdOrderKey`):
- `ord_<uuid>` ORDER: holdId, eventId, userId, seatIds, totalPrice, status, createdAt, expiresAt,
  email?, paymentKey, paymentMethod, paymentId, paymentResult, paidAt, tickets, emailStatus, failureReason, refundStatus.
- `HOLD#<holdId>` HOLD_CLAIM: targetOrderId; không có khóa GSI.

`TicketsTable` PK `ticketId`: orderId, userId, eventId, seatId, status `VALID`, qrCode, issuedAt, s3Key.
Wallet (O11) và check-in (O8) sẽ cần GSI theo user/qrCode khi làm P1.

## Quyền

- API role: GetItem/Query/UpdateItem trên Orders, PutItem chỉ trong transaction,
  `StartSyncExecution` seat-get-hold, `StartExecution` payment workflow.
- Payment role: Orders Get/Update, Tickets Get/Put, `s3:PutObject` dưới `tickets/*`,
  Start bind/confirm/release của Seat, PutEvents lên bus, `ses:SendEmail`.
- Không role nào của Order được đọc hoặc ghi bảng Seat.
