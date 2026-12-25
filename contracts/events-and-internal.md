# Event và internal contract Seat ↔ Order — đang chạy trên AWS (ap-south-1)

Đề xuất Confirm Sale nội bộ qua IAM trong Docs đã được hiện thực bằng Step
Functions Express do Seat sở hữu. Order chỉ được `StartExecution` /
`StartSyncExecution` các state machine này bằng IAM role của mình, không đọc/ghi
bảng Seat và không chuyển tiếp token của buyer. Khôi và Minh vẫn cần review.

## Internal Seat operations (stack `flashticket-seat-integration-dev`)

| State machine | Input | Output | Ai gọi |
| --- | --- | --- | --- |
| `flashticket-seat-get-hold-dev` | `{holdId, userId}` | `{found:false}` hoặc `{found:true, hold:{holdId,eventId,userId,seatIds,totalPrice,expiresAt(epoch s),status,boundOrderId?}}` | Order O1 (StartSyncExecution) |
| `flashticket-seat-bind-hold-dev` | `{holdId, userId, orderId}` | `{result:"BOUND", hold}` hoặc `{result:"REJECTED", reason}` | Payment workflow |
| `flashticket-seat-confirm-sale-dev` | `{holdId, orderId}` | `{result:"SOLD", seatIds}` hoặc `{result:"REJECTED", reason}`; lỗi `SaleNotConfirmed` khi không xác định | Payment workflow |
| `flashticket-seat-release-hold-dev` | `{holdId, mode:"ORDER_FAILED", orderId}` hoặc `{holdId, mode:"EXPIRE", expiresAt}` | `{result:"RELEASED"\|"EXPIRED"\|"NOOP", reason?}` | Payment workflow, Scheduler |

Quy tắc:
- **Bind**: điều kiện `status=HELD`, đúng `userId`, `expiresAt > now`, chưa bound hoặc bound
  cùng order. Bind lại cùng order là idempotent; order khác bị `HOLD_BOUND_TO_OTHER_ORDER`.
  Hold đã bound không bị buyer nhả (S6 trả `HOLD_BOUND_TO_ORDER`) và không bị Scheduler nhả.
  Vì vậy race "payment sát hạn" được chốt tại bind: hết hạn trước thì bind thất bại, bind trước thì không hết hạn.
- **Confirm Sale**: một TransactWriteItems: hold `HELD→SOLD` (`soldOrderId`), mỗi ghế
  `HELD→SOLD` có `orderId` và tăng `revision`, xóa holdId khỏi `activeHoldIds`.
  `reservedCount` giữ nguyên nên ghế SOLD vẫn tính vào giới hạn 4 ghế/user/event.
  Gọi lại cùng orderId trả SOLD; không bao giờ rollback SOLD.
- **Release ORDER_FAILED**: chỉ hold đang bound đúng order; ghế về AVAILABLE, counter giảm,
  hold `RELEASED` với `releaseReason=ORDER_FAILED`.
- **Release EXPIRE**: chỉ hold chưa bound, `expiresAt` khớp payload và đã qua hạn
  (nếu bị gọi sớm thì chờ tới hạn). Retry hoặc callback cũ là NOOP.

## Domain events — bus `flashticket-events-dev`

Mọi event có `detail.version="1"`, `detail.messageId` (khóa chống trùng) và `detail.occurredAt` (UTC ISO 8601).
Consumer phải idempotent theo `messageId` và không giả định thứ tự.

| source / detail-type | Phát bởi | detail |
| --- | --- | --- |
| `flashticket.seat` / `SeatChanged` | Pipe từ Seats Stream | `eventId, seatId, status, revision` |
| `flashticket.seat` / `HoldExpired` | Pipe từ Holds Stream (HELD→EXPIRED) | `holdId, eventId, userId, expiresAt` |
| `flashticket.order` / `OrderPaid` | Payment workflow, sau Confirm Sale | `orderId, holdId, eventId, userId, seatIds, totalPrice, currency, ticketIds` |
| `flashticket.order` / `OrderFailed` | Payment workflow | `orderId, holdId, eventId, userId, reason, refundStatus` |

`messageId` của SeatChanged/HoldExpired là ID record của DynamoDB Stream; của OrderPaid/OrderFailed là `OrderPaid-<orderId>` / `OrderFailed-<orderId>`.
Mọi event `flashticket.*` được ghi vào log group `/aws/events/flashticket-events-dev` trong 7 ngày để kiểm tra.
Realtime cho frontend (Minh) có thể subscribe `SeatChanged` bằng một rule trên bus này; reconnect vẫn phải đọc lại S3 đủ trang và so `revision`.

Hiện cả hai service ở cùng account của Thái. Khi tách account, Seat cấp role cho Order assume để gọi các state machine trên,
và bus cần resource policy cho account Order; chưa cấu hình phần cross-account.
