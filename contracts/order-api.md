# Order API — O1/O3/O4 implementation, chờ nghiệm thu tích hợp

Base URL lấy từ output OrderApiBaseUrl sau deploy. Hiện chưa có endpoint AWS.
JSON camelCase, UTC ISO 8601, VND số nguyên. Cognito ID token của cùng app client
với Seat: `Authorization: Bearer <token>`.

| Route | Input | Kết quả |
| --- | --- | --- |
| POST /orders | JSON chỉ có `holdId` | 201 Order mới hoặc 200 Order cũ của cùng hold/owner; Location trỏ /orders/{orderId} |
| GET /orders/{orderId} | orderId | 200 Order; người khác hoặc không có đều 404 |
| GET /orders | limit 1–100, nextToken tùy chọn | 200 `{orders: Order[], nextToken: string hoặc null}`; chỉ user đã đăng nhập |

Order gồm `orderId`, `holdId`, `eventId`, `userId`, `seatIds`, `totalPrice`,
`currency=VND`, `status=PENDING`, `createdAt`, `expiresAt` gốc của hold.
Không nhận userId, email, seatIds, giá hoặc trạng thái từ POST body.

PENDING là snapshot tạo đơn, **chưa bind giữ ghế** và không chứng minh hold còn
hiệu lực tại thời điểm đọc. Retry cùng hold không kéo dài expiresAt. Danh sách
GSI có thể chậm hơn GET theo ID. Giữ nextToken nguyên vẹn khi gọi trang tiếp.

Lỗi dùng `{ "error": { "code": "...", "message": "..." } }`:

| HTTP | Code |
| --- | --- |
| 400 | INVALID_REQUEST |
| 401 | UNAUTHORIZED |
| 404 | HOLD_NOT_FOUND, ORDER_NOT_FOUND, ROUTE_NOT_FOUND |
| 409 | HOLD_NOT_ACTIVE |
| 502 | INVALID_SEAT_RESPONSE |
| 503 | SEAT_UNAVAILABLE, SEAT_AUTH_UNAVAILABLE, ORDER_BUSY, ORDER_UNAVAILABLE |

Khi POST timeout/503, retry cùng holdId; không chuyển sang hold khác để giải
quyết kết quả ghi không rõ. Transaction claim giúp request tiếp tìm lại order.
Không coi 503 là bằng chứng chắc chắn chưa ghi dữ liệu.

Chưa có route `/pay`, vé, check-in hoặc internal bind/Confirm Sale. Contract
này cần review Cognito/delegation với Minh; không thay contract public Seat.
