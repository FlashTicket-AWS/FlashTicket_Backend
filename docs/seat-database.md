# SEAT-02 — thiết kế dữ liệu và access patterns

> Cập nhật 2026-12-25: SEAT-12/14/15 và luồng Order đang chạy thật trên AWS bằng Step Functions + EventBridge (không Lambda). Xem [order-service.md](order-service.md) và [contract](../contracts/events-and-internal.md).

Thiết kế cho tài khoản Thái, region Mumbai `ap-south-1`, DynamoDB on-demand.
Ba bảng bám sơ đồ sơ bộ trong Google Docs; đã tạo và seed trên AWS.
Xem [bằng chứng triển khai](aws-data-deployment.md). Transaction/counter đã implement và test trực tiếp DynamoDB;
xem [kết quả giữ ghế](seat-holds.md). Lambda/API và Scheduler chưa deploy.

## Access patterns

| Nghiệp vụ | Bảng / key / cách đọc |
| --- | --- |
| S1 danh sách sự kiện | Events: Scan có Limit/ExclusiveStartKey cho bản đầu, không scan toàn bộ trong một request |
| S2 chi tiết sự kiện | Events: GetItem(eventId), consistent read |
| S3 sơ đồ ghế | Seats: Query(eventId), consistent read, phân trang seatId |
| S4 giữ 1–4 ghế | TransactWriteItems: seat updates + hold put + counter update trong cùng transaction |
| S5 xem hold | Holds: GetItem(holdId), kiểm tra chủ sở hữu từ Cognito sub |
| S6 bỏ giữ | Transaction kiểm tra hold/seat ownership rồi nhả seats và giảm counter |
| Hết hạn hold | Scheduler cung cấp holdId; GetItem rồi transaction kiểm tra expiresAt/holdId/boundOrderId |
| Đồng bộ frontend | Seats Streams NEW_AND_OLD_IMAGES; consumer chỉ phát seat items, bỏ counter items |

S1 dùng Scan vì bảng gốc chỉ có PK eventId. Đây là giới hạn của foundation;
khi cần danh sách theo ngày/trạng thái, cả nhóm cần thống nhất GSI và API lọc.
Không thêm GSI suy đoán chưa có access pattern. Chưa cần GSI để lookup hold theo ID.

## Item shapes

Events: PK `eventId` (`evt_*`), `name`, `startsAt` UTC ISO 8601, `venue`.

Seats: PK `eventId`, SK `seatId`. Seat thường: `entityType=SEAT`, `price`
(VND nguyên), `status=AVAILABLE|HELD|SOLD`, `revision` (Number tăng dần).
Khi HELD: có `holdId`, `userId`, `expiresAt` (epoch seconds). Khi SOLD bổ sung
`orderId`. Chưa seed HELD/SOLD.

Counter hiện lưu trong Seats cùng partition sự kiện, SK `COUNTER#<CognitoSub>`,
`entityType=USER_EVENT_COUNTER`, `reservedCount`, `activeHoldIds` (String Set).
Set dùng để phục hồi các hold hết hạn đang chiếm quota, thêm/xóa trong cùng transaction. S3 dùng filter `entityType=SEAT`
để không trả item counter. Limit của DynamoDB tính item đã xét, nên có thể có
trang rỗng vẫn còn nextToken; client phải đọc đến khi nextToken=null.

Holds: PK `holdId` (`hold_*`), `eventId`, `userId`, danh sách `seatIds`, giá chốt
trên server, `status`, `expiresAt` epoch seconds, optional `boundOrderId`.
`ttl` chỉ thêm cho hold đã terminal theo retention được nhóm chốt. Không đặt
TTL cho hold HELD: nếu xóa item sớm, consumer không còn dữ liệu để nhả ghế/counter.

## Transaction giữ ghế — đã implement trong adapter DynamoDB

1. Đọc event/giá từ dữ liệu của Seat. Validate 1–4 seat IDs riêng biệt.
2. Tạo holdId và expiresAt = server UTC + 10 phút.
3. Cùng một TransactWriteItems:
   - Mỗi seat: chỉ update nếu `status=AVAILABLE`, giá/revision vẫn khớp bản đọc;
     ghi holdId/userId/expiresAt, tăng revision.
   - Put hold với condition `attribute_not_exists(holdId)`.
   - Update counter: khởi tạo 0 nếu chưa có, cộng số ghế với condition
     `attribute_not_exists(reservedCount) OR reservedCount <= 4 - requestedCount`.
4. Bất kỳ condition nào fail thì không update item nào. Không dùng read-count-write
   ngoài transaction để kiểm soát giới hạn.

`reservedCount` dự kiến đếm cả HELD và SOLD chưa bị hủy, nên HELD → SOLD không
giảm counter. Cần nhóm xác nhận cách hiểu giới hạn 4 ghế trước khi implement.

## Nhả / hết hạn / thanh toán

- Nhả hold cần condition trạng thái đang HELD, đúng holdId trên mọi seat; counter
  giảm trong cùng transaction và có condition không âm. Retry terminal là no-op.
- Scheduler không đảm bảo chính xác từng mili giây. API kiểm tra expiresAt theo
  server, không chấp nhận hold quá hạn; khi Scheduler trễ có thể chưa nhả seat vật lý.
- Không nhả bằng TTL. Scheduler và tác vụ phục hồi đều cần idempotency.
- Một hold chỉ bind một order bằng conditional update; bind lại cùng order là
  idempotent, order khác bị từ chối. Internal auth/endpoint còn cần duyệt với Khôi.
- Đề xuất Confirm Sale phải kiểm tra boundOrderId, HELD, expiresAt > now và
  ownership trong transaction; cập nhật seat SOLD + hold terminal cùng nhau.
- Confirm thất bại không rõ kết quả: truy vấn/retry theo orderId; không nhả hoặc
  hoàn tiền vội. Consumer trùng/sai thứ tự không được rollback SOLD.

## Snapshot và realtime

S3 phân trang không phải snapshot nguyên tử của toàn sự kiện. FE phải gom mọi
trang và reconcile revision với event realtime. Streams và counter filter mới
được khai báo; chưa có publisher/broadcast hoặc kết quả test cross-account.

## Kiểm chứng hiện tại và phần còn chờ

TC01–04 đã test DynamoDB thật, gồm 100 request từ 4 OS process. Primitive hết hạn
đã test với clock inject trên fixture thật; TC05 Scheduler thực tế vẫn còn chờ;
TC14 payment sát hạn; TC15 event trùng/sai thứ tự. Test RAM trong một process
không phải bằng chứng cho các transaction thật.
