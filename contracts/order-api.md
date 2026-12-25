# Order API — O1–O4 và luồng thanh toán

Base URL lấy từ output `OrderApiBaseUrl` sau deploy. **Chưa có endpoint AWS**: account đang bị chặn
Lambda và chưa có Cognito của Minh. Workflow phía sau (Step Functions, DynamoDB, S3, EventBridge) đã chạy thật.
JSON camelCase, UTC ISO 8601, VND số nguyên. `Authorization: Bearer <Cognito ID token>`.

| Route | Input | Kết quả |
| --- | --- | --- |
| POST /orders | JSON chỉ có `holdId` | 201 Order mới hoặc 200 Order cũ của cùng hold/owner; `Location` |
| POST /orders/{orderId}/pay | Header `Idempotency-Key` (8–128 ký tự `A-Za-z0-9_-`), JSON chỉ có `paymentMethod` | 202 Order `PROCESSING`; 200 khi đã xong (PAID/FAILED) |
| GET /orders/{orderId} | orderId | 200 Order; người khác hoặc không có đều 404 |
| GET /orders | limit 1–100, nextToken tùy chọn | 200 `{orders, nextToken}`; chỉ user đã đăng nhập |

`paymentMethod` là token của **cổng thanh toán giả lập** theo yêu cầu đồ án: `sim_ok` duyệt,
`sim_decline` từ chối. Không nhận số thẻ, số tiền hoặc giá từ client.

Order: `orderId, holdId, eventId, userId, seatIds, totalPrice, currency=VND, status, createdAt, expiresAt`
và khi có: `paymentMethod, paymentResult, failureReason, refundStatus, emailStatus, paidAt,
tickets[{ticketId, seatId, qrContent}]`. Không trả email hoặc Idempotency-Key.

Trạng thái: `PENDING → PROCESSING → PAID | FAILED`, `PENDING → EXPIRED` (khi Seat phát HoldExpired).
Client poll GET /orders/{orderId} sau 202 cho tới PAID/FAILED. `qrContent` (`FT1:<ticketId>:<code>`)
là nội dung để render mã QR; chỉ owner xem được.

Idempotency: một order chỉ có một lần thanh toán. Retry cùng key và cùng payload trả trạng thái hiện tại;
key khác → 409 `PAYMENT_ALREADY_SUBMITTED`; cùng key khác payload → 422 `IDEMPOTENCY_KEY_REUSED`.
Workflow dùng `orderId` làm tên execution nên không thể chạy hai lần.

| HTTP | Code |
| --- | --- |
| 400 | INVALID_REQUEST, IDEMPOTENCY_KEY_REQUIRED, INVALID_PAYMENT_METHOD |
| 401 | UNAUTHORIZED |
| 404 | HOLD_NOT_FOUND, ORDER_NOT_FOUND, ROUTE_NOT_FOUND |
| 409 | HOLD_NOT_ACTIVE, ORDER_EXPIRED, PAYMENT_ALREADY_SUBMITTED |
| 422 | IDEMPOTENCY_KEY_REUSED |
| 502 | INVALID_SEAT_RESPONSE |
| 503 | SEAT_UNAVAILABLE, ORDER_BUSY, ORDER_UNAVAILABLE, PAYMENT_UNAVAILABLE |

`failureReason`: `PAYMENT_DECLINED`, `HOLD_NOT_ACTIVE`, `HOLD_NOT_FOUND`, `PRICE_MISMATCH`, `SALE_NOT_CONFIRMED`.
`emailStatus`: `SENT`, `FAILED`, `SKIPPED`; email lỗi không đổi PAID và không mất vé.
Khi POST timeout/503, retry cùng holdId hoặc cùng Idempotency-Key; không coi 503 là chắc chắn chưa ghi.
Cancel/refund, voucher, check-in, transfer, wallet và dashboard (P1) chưa có route.
