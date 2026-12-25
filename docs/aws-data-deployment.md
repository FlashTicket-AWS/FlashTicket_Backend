# AWS Seat data — kết quả triển khai thực tế

> Cập nhật 2026-12-25: SEAT-12/14/15 và luồng Order đang chạy thật trên AWS bằng Step Functions + EventBridge (không Lambda). Xem [order-service.md](order-service.md) và [contract](../contracts/events-and-internal.md).

## Phạm vi đã thực hiện

Thái chọn dùng Mumbai vì tài khoản Project được gán region `ap-south-1`.
Đây là thay đổi so với kế hoạch gốc Singapore; không tự đổi tài khoản hoặc
Cognito của Minh và Khôi.

- Profile local: `flashticket-seat`, region mặc định đã đổi sang `ap-south-1`.
- Account ID đã xác minh: `343777948762`.
- CloudFormation stack: `flashticket-seat-data-dev`, trạng thái **UPDATE_COMPLETE** sau khi bật Holds Stream tại chỗ cho SEAT-12.
- Chỉ tạo ba bảng dữ liệu Seat. Chưa deploy Lambda/API, Scheduler, EventBridge
  consumer, realtime hoặc tài nguyên của Order/Frontend.

| Vai trò | Tên bảng AWS |
| --- | --- |
| Events | `flashticket-seat-data-dev-EventsTable-15X6QKI1EUAOH` |
| Seats | `flashticket-seat-data-dev-SeatsTable-1A6FSVWL7KTUA` |
| Holds | `flashticket-seat-data-dev-HoldsTable-16TWG21MF5FU0` |

Tên bảng lấy từ outputs của stack, không hardcode vào Lambda. Stack API sau này
import exports của data stack để dùng lại bảng, không tạo bộ bảng thứ hai.

## Readback đã đạt

- Cả ba bảng ACTIVE, billing mode PAY_PER_REQUEST (on-demand).
- Events PK `eventId`; Seats PK `eventId`, SK `seatId`; Holds PK `holdId` theo template.
- Đã seed và đọc lại `evt_01`, 20 ghế A01–A20.
- Mỗi ghế có status AVAILABLE, price 250000 VND, revision 0.
- Holds có 0 item ở thời điểm kiểm tra.
- Chạy seed lần hai thành công: 21 item đã có đều được bỏ qua bằng conditional put.
- Seats stream `NEW_AND_OLD_IMAGES` được bật; chưa có consumer phát SeatChanged.
- Holds TTL `ttl` ENABLED. Không đặt TTL cho hold HELD; TTL không phải cơ chế nhả ghế.

Bằng chứng machine-readable: [seat-data-mumbai.json](evidence/seat-data-mumbai.json).
Đây là bằng chứng hạ tầng/seed, **không phải kết quả test transaction, payment,
authorizer, load hoặc luồng mua vé end-to-end**.

## Xem trên Console

1. Đăng nhập đúng project/tài khoản Thái.
2. Mở DynamoDB → Tables ở Mumbai (`ap-south-1`), tìm tiền tố
   `flashticket-seat-data-dev-`.
3. Chọn Events/Seats → Explore table items để xem dữ liệu demo.
4. Mở CloudFormation → `flashticket-seat-data-dev` → Resources/Outputs để xem
   resource ownership và tên bảng/ARN xuất ra.

Không dùng region Singapore hoặc us-east-1 để kiểm tra bộ tài nguyên này.
Lệnh đọc DynamoDB tại các region khác đã bị SCP từ chối; không cần tạo thêm IAM
user hoặc sửa SCP để dùng bảng ở Mumbai. Banner hạn chế trên Settings có thể
vẫn còn; việc tạo data stack thành công không chứng minh mọi dịch vụ đã mở quyền.

## Chạy lại kiểm tra

Từ root repo:

```powershell
pwsh -File seat-service/scripts/verify-seed.ps1 -ExpectedAccountId 343777948762
```

Script chỉ đọc và kiểm tra fixture ban đầu. Nếu sau này ghế đã HELD/SOLD,
script sẽ báo fixture không còn ở trạng thái seed; không tự reset hoặc ghi đè.
Không dùng script scan demo này như endpoint hoặc tác vụ production.

## Việc tiếp theo

1. S4–S6 đã implement và test trực tiếp DynamoDB; xem [seat-holds.md](seat-holds.md).
   Việc tiếp theo là deploy API khi có auth config và thêm Scheduler; không deploy RAM store.
2. Có thể tiếp tục độc lập với Khôi cho hold/release/quota; bind order và Confirm
   Sale vẫn cần chốt với Khôi.
3. Nhận thông số Cognito/CloudFront từ Minh và kiểm chứng tích hợp khác region
   trong loại tài khoản Project trước khi deploy API.
4. Thêm Scheduler và event flow theo mốc MVP; stream được bật chưa đồng nghĩa
   realtime đã hoạt động.

## Chi phí và vòng đời dữ liệu

Ba bảng là tài nguyên thật, dùng on-demand; seed/read có thể tiêu credit theo
usage. Chưa đo hóa đơn, không khẳng định bằng 0. Bảng không có lượng capacity
provisioned cố định và chưa có load test hoặc tác vụ chạy lặp được tạo.

Xem [hướng dẫn hạ tầng](../seat-service/infra/README.md) để cleanup đúng thứ tự.
Xóa data stack sẽ xóa bảng/dữ liệu dev, chỉ thực hiện khi được chủ động yêu cầu.
