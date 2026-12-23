# Đọc frontend của Minh — các điểm tích hợp với backend

Nguồn đọc: checkout `FlashTicket_Frontend`, nhánh `develop` ở cùng thư mục
`AWS Project Flash Ticket`. Đây là kiểm tra source/tài liệu local, không phải
kiểm tra tài khoản AWS của Minh. Không sửa file hoặc cấu hình frontend.

## Tình trạng quan sát được

- React/Vite đã có cấu trúc thư mục, tooling và màn hình chào Under Development.
- `web/src/App.jsx` chưa có trang Login/Register, sự kiện, sơ đồ ghế hoặc checkout.
- Chưa có API client, auth context, JWT lifecycle hoặc WebSocket implementation.
- `infra/` và `realtime/` là placeholder.
- `web/.env.example` có region và các biến cấu hình nhưng ID/URL đang để trống;
  không có `web/.env.local` hoặc `web/.env` tại thời điểm đọc.
- `docs/cognito-setup.md` ghi Minh đã cấu hình và thử Hosted UI thủ công ở
  Singapore. Đó là kết quả Minh báo cáo; chưa được xác minh độc lập qua AWS.

## Region phải ghi tách biệt

| Phần | Region / tình trạng |
| --- | --- |
| Seat Service của Thái | Mumbai `ap-south-1`, theo tài khoản Project và quyết định của Thái |
| Frontend/Cognito của Minh | Tài liệu hiện ghi Singapore `ap-southeast-1`; không tự đổi |
| Order Service của Khôi | Chưa xác nhận region thực tế |

Không thay `VITE_AWS_REGION` của Minh thành Mumbai chỉ vì Seat dùng Mumbai:
biến này hiện được dự kiến cho Cognito của Minh. Seat API có base URL riêng.
Tài khoản Project có giới hạn cross-region/cross-project nên phải test cách
dùng Cognito Singapore cho API Mumbai trước khi coi auth integration là xong.

## Thông số cần nhận

| Cấu hình | Nguồn / sử dụng |
| --- | --- |
| User Pool ARN và issuer | Minh cung cấp để backend cấu hình authorizer |
| App Client ID | Minh cung cấp; backend kiểm tra `aud`, chỉ nhận ID token đã được authorizer xác minh |
| CloudFront origin | Minh cung cấp khi có hosting để CORS đúng origin |
| Seat API URL | Thái cung cấp sau khi deploy API; Minh đặt `VITE_SEAT_API_URL` |
| Order API URL | Khôi cung cấp sau khi deploy API; Minh đặt `VITE_ORDER_API_URL` |
| WebSocket URL | Minh cung cấp khi realtime đã triển khai |

Pool ID, public App Client ID và API URL là cấu hình chia sẻ được. Không yêu cầu
password, AWS credentials, client secret, JWT hoặc mã MFA của Minh.

## Hành vi cần khớp khi frontend triển khai

1. Login hoàn tất mới gọi API AWS với Cognito ID token; không dùng `X-User-Id`.
2. S1/S3 có `nextToken`; frontend đọc đủ trang. Không chỉ hiển thị trang 20 ghế
   rồi coi đó là toàn bộ sơ đồ.
3. VND số nguyên, thời gian UTC ISO 8601, countdown dựa `expiresAt` server.
4. S4 giai đoạn đầu trả 201 + holdId. Chỉ chuyển sang 202/requestId khi hai bên
   thống nhất queue contract; chưa có HoldProcessed realtime hoạt động.
5. Reconnect cần snapshot + reconcile revision; snapshot phân trang không nguyên tử.
6. Chuẩn lỗi `{error:{code,message}}`; UI cần xử lý ghế bận, quá hạn, lỗi auth và retry.

Nhánh frontend hiện dùng `develop`, khác tên `dev` của backend theo chat.
Không tự đổi branch hoặc merge code hai repo. Thay đổi contract cần Minh, Thái
và Khôi review cùng nhau.
