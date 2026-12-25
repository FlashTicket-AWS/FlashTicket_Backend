# Backend — các bước tiếp theo

> Thái đã tiếp quản code Order O1/O3/O4 theo yêu cầu mới. Tiến độ thực tế và phần còn thiếu: [order-service.md](order-service.md). Danh sách phía dưới là lộ trình gốc.

## Thái

1. Chạy starter local, xem contract và kiểm tra trên Postman.
2. Chốt access patterns Events/Seats/Holds, counter user/event, một hold/một order.
3. Tách adapter RAM thành DynamoDB với TransactWriteItems/conditional writes;
   test nhiều process và request đồng thời trên database thật.
4. Thêm Cognito authorizer, kiểm tra ownership bằng danh tính đã verify và CORS.
5. Nhả hết hạn bằng Scheduler, kiểm tra holdId/expiresAt để không nhả hold mới.
6. Streams → EventBridge → frontend; consumer chống event trùng/sai thứ tự.

## Khôi

1. Setup Order Service C# riêng; thiết kế Orders/Tickets và access patterns.
2. Thống nhất với Thái cách xác thực hold, giá, ownership và gắn một order duy nhất.
3. Tạo/xem đơn; payment idempotent và Step Functions.
4. Thống nhất Confirm Sale/recovery trước khi đánh dấu PAID và phát vé.
5. QR trong S3 private, email retry độc lập; SES lỗi không làm mất vé đã mua.

## Cả nhóm cần chốt

- API/event schemas và error codes; ID token/Cognito configuration từ Minh.
- Confirm Sale nội bộ vẫn là đề xuất, chưa tự coi là quyết định đã duyệt.
- Nếu payment đã chạy nhưng kết quả confirm sale không rõ: truy vấn/retry an toàn,
  không vội nhả ghế hoặc hoàn tiền khi chưa xác định kết quả.
- Có môi trường AWS mới triển khai, đo latency/errors/throttling và test tích hợp.
- P1 (queue, waiting room, admin, voucher...) để sau khi MVP chạy ổn.
