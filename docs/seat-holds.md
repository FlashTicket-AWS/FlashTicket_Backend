# SEAT-08–11 — DynamoDB giữ/nhả ghế

> Cập nhật 2026-12-25: SEAT-12/14/15 và luồng Order đang chạy thật trên AWS bằng Step Functions + EventBridge (không Lambda). Xem [order-service.md](order-service.md) và [contract](../contracts/events-and-internal.md).

## Trạng thái thực tế

Đã implement adapter DynamoDB và handler S4–S6 trong `seat-service/src/SeatService.Lambda/`.
Đã chạy kiểm tra bằng AWS SDK vào ba bảng Seat ở Mumbai, sử dụng IAM role session
của profile `flashticket-seat`. Đây **chưa phải API Gateway/Lambda đã deploy**.
Chưa kiểm chứng token Cognito thật, luồng Order hoặc Scheduler.

Bằng chứng: [dynamodb-holds-checks.json](evidence/dynamodb-holds-checks.json).
Không sửa `evt_01` và 20 ghế mẫu. Fixture `evt_it_<runId>_*` được tạo riêng và
đã cleanup thành công. Lambda/IAM/API template mới chỉ lint/build local.

## Những gì đã kiểm tra

| Trường hợp | Kết quả AWS thực tế |
| --- | --- |
| TC01 — 100 yêu cầu cùng một ghế từ 4 OS process | 1 thành công, 99 SEAT_NOT_AVAILABLE, không có lỗi SERVICE_BUSY |
| TC02 — bundle có ghế bận và hai bundle đồng thời có ghế giao nhau | Không giữ một phần; chỉ một bundle thắng, đúng 2 ghế được giữ |
| TC03–04 — input sai, 20 request cùng user/event | Input bị từ chối; đúng 4 ghế và reservedCount=4 |
| Ownership | User khác không đọc/nhả hold; trả HOLD_NOT_FOUND |
| Release đồng thời/retry 5 lần | Counter chỉ giảm một lần, revision không tăng do retry, quota dùng lại được |
| Hết hạn ở expiresAt, re-hold, nhả hold cũ | Dùng đồng hồ inject trên fixture thật; không nhả nhầm hold mới; phục hồi quota quá hạn |
| Hold có boundOrderId | Không cho buyer nhả hoặc helper hết hạn nhả trực tiếp |

10 kiểm tra handler local cover route, claims, payload, error và Location/204.
Chúng dùng fake authorizer/service, không phải kiểm tra chữ ký token hoặc auth AWS.
Các test DynamoDB là runner console, chưa chuyển thành suite xUnit.

## S4 — tạo hold

`POST /events/{eventId}/holds` nhận JSON `{ "seatIds": ["A01", "A02"] }`.
Danh tính luôn từ Cognito `sub` do API Gateway authorizer cung cấp. Không tin
header `X-User-Id`; JSON chứa trường ngoài `seatIds` bị từ chối.

- Chỉ 1–4 seat IDs khác nhau; không cho chọn key nội bộ `COUNTER#...`.
- Giá đọc từ inventory của Seat, không nhận từ frontend.
- Cùng một TransactWriteItems: event condition check, update mỗi seat với condition
  AVAILABLE/giá/revision, put hold duy nhất, cập nhật counter user/event.
- Condition của counter bảo đảm tổng reservedCount không vượt 4. Không dùng
  read-count-write ngoài transaction để quyết định quota.
- Response 201 có holdId, seatIds, totalPrice, expiresAt và Location gồm API stage.
- Thời hạn lưu epoch seconds, trả UTC ISO 8601; client dùng expiresAt của server.
- Retry nội bộ transaction giữ nguyên ClientRequestToken (32 ký tự) và payload.
  Chưa có idempotency key cho HTTP S4; không coi retry HTTP là cùng một hold.

## S5/S6 — xem, nhả và phục hồi quá hạn

`GET /holds/{holdId}` và `DELETE /holds/{holdId}` kiểm tra chủ hold bằng Cognito sub.
Nhả ghế, chuyển hold terminal, giảm counter và xóa hold khỏi activeHoldIds cùng
một transaction. Điều kiện kiểm tra HELD/holdId/userId/expiresAt trên đúng ghế.
Retry RELEASED/EXPIRED là no-op. State khác bị từ chối; không rollback SOLD.

Counter lưu tại Seats, `seatId=COUNTER#<sub>`, có entityType USER_EVENT_COUNTER,
reservedCount và activeHoldIds (String Set). Set có tối đa bốn active hold theo quota.
S3 không trả item counter. Khi xác nhận bán trong tương lai, cần thống nhất cách
duy trì reservedCount cho SOLD và xóa activeHoldIds; chưa có implementation bán vé.

Helper `ExpireIfDue` chỉ nhả hold HELD đã đến hạn, không có boundOrderId. Nó được
gọi khi đọc hold hoặc khi request mới phát hiện ghế/quota bị chiếm bởi hold quá hạn.
**Chưa có tác vụ chạy nền sau đúng 10 phút.** Nếu không có request tiếp theo, ghế
có thể vẫn ở trạng thái HELD đến khi stack Scheduler SEAT-12 được deploy thành công.

Không đặt TTL cho hold HELD. Hiện terminal hold cũng chưa được tự gắn TTL vì
retention cần thống nhất; test fixture được cleanup riêng.

## Guard với Order, chưa phải tích hợp Order

Nếu hold có boundOrderId, nhả bị chặn bằng condition trong transaction và trả
HOLD_BOUND_TO_ORDER. Đây là guard để tránh nhả trong tương lai khi order đang
xử lý; test đặt field trực tiếp trong fixture. Chưa có endpoint bind, Confirm
Sale, xác thực service-to-service hoặc cơ chế recovery thống nhất với Khôi.

## Quyền trong SAM

- GetItem cho ba bảng, Query Seats và Scan Events phục vụ các access patterns.
- ConditionCheckItem Events, UpdateItem Seats, PutItem/UpdateItem Holds chỉ khi
  `dynamodb:EnclosingOperation=TransactWriteItems`.
- Không cấp DeleteItem hoặc Scan Holds cho Lambda. Suite test dùng profile của
  người phát triển để tạo/dọn fixture, không dùng policy Lambda để cleanup.

[AWS IAM cho transaction](https://docs.aws.amazon.com/amazondynamodb/latest/developerguide/transaction-apis-iam.html)
kiểm tra quyền theo từng thao tác item; không tạo policy với action giả định
`dynamodb:TransactWriteItems`.

## Chạy lại khi chủ động muốn dùng AWS

```powershell
aws login --profile flashticket-seat
pwsh -File seat-service/scripts/check-holds.ps1 -ExpectedAccountId 343777948762 -AllowAwsWrites
```

Runner buộc xác nhận account, kiểm tra region ARN, tạo event fixture mới,
chạy tối đa 100 request tranh ghế từ 4 process rồi dọn riêng dữ liệu run đó.
Không dùng suite này trên database production lớn: fixture lookup có scan Holds.
Nếu process bị dừng cưỡng bức hoặc cleanup lỗi, xem runId/evidence và dọn đúng
fixture; không xóa cả bảng hay reset inventory để xử lý.

Sau test có thể chạy `verify-seed.ps1` để xác nhận demo gốc vẫn nguyên vẹn.

## Chưa được đánh dấu hoàn tất

- TC05 về Scheduler thật vẫn chưa nghiệm thu; fake clock chỉ kiểm tra primitive.
- TC06–09 và TC14–15 của luồng payment/event chưa nghiệm thu.
- Chưa có 500–1.000-user load test, API auth test thật hoặc E2E frontend.
- Chưa cập nhật trạng thái Google Sheets. Review contract/PR rồi cập nhật bằng
  chứng đúng phạm vi đã kiểm tra.
