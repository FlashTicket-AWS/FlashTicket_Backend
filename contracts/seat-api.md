Bản dưới mô tả API RAM local. Contract AWS nháp tại [seat.openapi.yaml](seat.openapi.yaml); code/template đã có S1–S6 nhưng Lambda/API AWS chưa deploy; test transaction xem ../docs/seat-holds.md.

# Seat API — local draft

Base URL: `http://127.0.0.1:5080`. JSON camelCase. Thời gian UTC ISO 8601,
giá VND số nguyên. Nhóm cần review trước khi dùng làm contract chính thức.

| API | Response thành công |
| --- | --- |
| GET /events | 200 `{ "events": [EventInfo] }` |
| GET /events/{eventId} | 200 EventInfo |
| GET /events/{eventId}/seats | 200 `{ "eventId": "evt_01", "seats": [SeatView] }` |
| POST /events/{eventId}/holds | 201 HoldView và Location header |
| GET /holds/{holdId} | 200 HoldView |
| DELETE /holds/{holdId} | 204, nhả lại hold đã kết thúc cũng trả 204 |

Ba route hold yêu cầu `X-User-Id` local. Khi lên AWS phải thay bằng Cognito
verified identity, không tin header này. Hold của người khác trả 404.

POST body: `{ "seatIds": ["A01", "A02"] }`.

EventInfo: `eventId`, `name`, `startsAt`, `venue`.
SeatView: `seatId`, `price`, `status` (AVAILABLE/HELD), `revision`.
HoldView: `holdId`, `eventId`, `userId`, `seatIds`, `totalPrice`, `expiresAt`,
`status` (HELD/RELEASED/EXPIRED).

| Status | error.code |
| --- | --- |
| 400 | INVALID_SEATS, INVALID_REQUEST |
| 401 | UNAUTHORIZED |
| 403 | LOCAL_ONLY |
| 404 | EVENT_NOT_FOUND, SEAT_NOT_FOUND, HOLD_NOT_FOUND |
| 409 | SEAT_LIMIT_EXCEEDED, SEAT_NOT_AVAILABLE |

Ví dụ: `{ "error": { "code": "SEAT_NOT_AVAILABLE", "message": "One or more seats are unavailable." } }`.

S4 hiện đồng bộ 201. Chưa có queue/202/requestId, không được giả định HoldProcessed
đã hoạt động. Chưa có endpoint nội bộ xác thực hoặc confirm sale dành cho Order.
