# FlashTicket — phân công và hướng dẫn công việc Backend

Tài liệu bàn giao cho **Thái (BE1 — Seat Service)** và **Khôi (BE2 — Order Service)**.
Mục tiêu là để hai người biết phần mình làm, thứ tự thực hiện và cách tích hợp.

Nguồn yêu cầu:

- [Google Docs — Project Overview & Team Roadmap](https://docs.google.com/document/d/15-OYCWVdJzZxp5ctxey5_kgHh6BdCqik6pKqjw7Wnq0/edit)
- [Google Sheets — Master Task Tracker](https://docs.google.com/spreadsheets/d/12U1t1MAigxflB5CzBZEU0oQrdyiFN0kcmKQ8edlbtys/edit)

Mã task và P0/P1 dưới đây giữ theo tracker gốc. Tài liệu này không thay thế
tracker và không tự đánh dấu task đã nghiệm thu. Deadline là mốc gốc của nhóm;
nếu chậm tiến độ thì cùng cập nhật lại, không bỏ qua P0 để chạy theo P1.

## 1. Đọc nhanh: hiện repo có gì?

Code nền tham chiếu: commit `6870af6` trên nhánh `thai`; tiến độ transaction mới xem [seat-holds.md](seat-holds.md).
Cập nhật triển khai: data stack Mumbai và seed đã chạy trên AWS; xem [aws-data-deployment.md](aws-data-deployment.md).

| Phần | Trạng thái thực tế |
| --- | --- |
| Seat Service chạy local | Có API xem sự kiện/ghế, giữ/nhả ghế và hết hạn; lưu RAM, restart mất dữ liệu |
| Kiểm tra | 7 kiểm tra RAM, 10 kiểm tra handler và HTTP smoke local; 6 nhóm kiểm tra DynamoDB thật đã đạt |
| Seat Lambda C# .NET 10 | Đã có S1–S6 dùng DynamoDB SDK; transaction đã test database thật, API chưa deploy |
| Hạ tầng Seat | Data stack đã chạy trên AWS; template S1–S6 import bảng và quyền transaction; Cognito/CORS mới kiểm tra local |
| Seed | Đã chạy conditional seed và readback 1 event/20 ghế trên AWS Mumbai |
| Giữ ghế bằng DynamoDB | Đã có transaction S4–S6 và quota, test AWS 100 request/4 process đạt; API/Scheduler chưa deploy |
| Scheduler SEAT-12 | Chạy thật bằng Step Functions + Pipes + Scheduler; TC05 đạt trên AWS; xem [seat-scheduler.md](seat-scheduler.md) |
| Order Service | Thái tiếp quản: O1–O4 code + payment workflow, vé, S3, event, HoldExpired chạy thật; E2E 5/5 trên AWS; API chờ Lambda/Cognito; xem [order-service.md](order-service.md) |
| AWS | Data Seat/Order, integration và workflow stacks đã chạy; account bị chặn compute (Lambda/ECS/EC2), xem [aws-lambda-access-blocker.md](aws-lambda-access-blocker.md) |
| Contract | Có bản nháp; thay đổi trong `contracts/` cần cả nhóm review |

**Cập nhật theo yêu cầu Thái:** Thái tiếp tục code phần Order trong nhánh `thai`, không đợi Khôi; bảng phân công bên dưới giữ vai trò gốc để đối chiếu tracker. Bản Order hiện có xem [order-service.md](order-service.md).
Runtime Order gọi Seat HTTPS thật; test doubles chỉ dùng trong project kiểm tra, không coi test local là tích hợp thành công.

## 2. Ai chịu trách nhiệm phần nào?

| Người | Phạm vi | Thư mục |
| --- | --- | --- |
| Thái | Sự kiện, ghế, hold, chống bán trùng, hết hạn, điều tiết tải | `seat-service/` |
| Khôi | Đơn hàng, thanh toán giả lập, vé QR, email, voucher, check-in | `order-service/` |
| Thái + Khôi + Minh | Request/response, event schema, auth, dữ liệu dùng để tích hợp | `contracts/`, `docs/` |
| Minh | Frontend, Cognito, hosting và WebSocket | Repo frontend riêng |

Mỗi người quản lý AWS account và chi phí của mình. Khôi gọi API Seat hoặc nhận
EventBridge event, **không truy cập trực tiếp bảng Events/Seats/Holds**. Thái cũng
không đọc/ghi bảng Orders/Tickets của Khôi. Không chia sẻ access key hay mật khẩu.

## 3. Luồng MVP hai bên phải hiểu giống nhau

1. Buyer đăng nhập bằng Cognito của Minh, xem sự kiện và ghế.
2. Seat giữ 1–4 ghế trong 10 phút, trả `holdId`, giá server và thời điểm hết hạn.
3. Order xác thực hold với Seat: đúng chủ, còn hạn, đúng ghế/giá; tạo đơn `PENDING`.
4. Buyer thanh toán với `Idempotency-Key`; Order chuyển `PROCESSING` có điều kiện,
   chạy Step Functions thanh toán giả lập.
5. Seat xác nhận ghế được bán theo cơ chế cả nhóm duyệt; chỉ sau khi xác định
   bán ghế thành công mới hoàn tất đơn `PAID` và phát vé.
6. Order tạo vé QR, lưu S3 private, gửi email; Minh hiển thị đơn/vé và ghế realtime.
7. Hold hết hạn hoặc payment thất bại phải nhả **đúng hold**, không nhả ghế đã
   thuộc hold mới hoặc đã bán.

**Chưa được tự coi bước 5 là đã chốt:** Docs đề xuất Confirm Sale nội bộ có IAM
SigV4 và recovery. Hai BE cần duyệt contract trước khi code tích hợp này.
Khi kết quả thanh toán/confirm không rõ, phải truy vấn hoặc retry an toàn;
không vội hoàn tiền hay nhả ghế. `OrderPaid` là thông báo sau xác nhận theo đề xuất đó.

## 4. Kế hoạch 6 tuần và phạm vi ưu tiên

| Tuần / deadline gốc | Thái | Khôi | Mốc |
| --- | --- | --- | --- |
| 1 — 15/12/2026 | Project, thiết kế DB, seed, REST/auth | Project, DB, REST/auth, thống nhất contract | Foundation |
| 2 — 22/12/2026 | S1–S6, giữ ghế transaction, giới hạn 4 ghế | Tạo/xem đơn, validate hold, payment, idempotency, workflow | Core services |
| 3 — 29/12/2026 | Scheduler, Streams, EventBridge, payment events | QR, S3 private, SES, OrderPaid/Failed, HoldExpired | MVP end-to-end |
| 4 — 05/01/2027 | Admin sự kiện, SQS | Hủy/hoàn tiền giả lập, voucher | P1 |
| 5 — 12/01/2027 | Waiting room, WAF, OrderCancelled | Transfer, check-in, ví vé, doanh thu, event mở rộng | P1 |
| 6 — 19/01/2027 | Concurrency/load test, docs | Failure/idempotency test, docs | Final |

**P0 bắt buộc. P1 chỉ bắt đầu khi MVP đã chạy và đạt yêu cầu.** Không bắt buộc
đợi đến tuần 6 mới viết test: test nghiệp vụ cần đi cùng implementation.

## 5. Toàn bộ task của Thái — 22 task

Cột bàn giao mô tả kết quả cần đạt, không có nghĩa code hiện tại đã hoàn thành.

| ID | Tuần | Ưu tiên | Task / kết quả cần bàn giao |
| --- | --- | --- | --- |
| SEAT-01 | 1 | P0 | Setup `seat-service/`, project C# Lambda, build được và có hướng dẫn chạy |
| SEAT-02 | 1 | P0 | Thiết kế Events/Seats/Holds theo access patterns, counter và điều kiện transaction |
| SEAT-03 | 1 | P0 | Tạo bảng và seed dữ liệu; không ghi đè inventory đang được giữ/bán |
| SEAT-04 | 1 | P0 | REST API Gateway, Cognito authorizer dùng pool của Minh, CORS exact origin |
| SEAT-05 | 2 | P0 | S1 `GET /events`, trả danh sách có phân trang |
| SEAT-06 | 2 | P0 | S2 `GET /events/{eventId}`, trả chi tiết hoặc lỗi rõ ràng |
| SEAT-07 | 2 | P0 | S3 `GET /events/{eventId}/seats`, trả ghế và revision; client đọc đủ các trang |
| SEAT-08 | 2 | P0 | S4 giữ 1–4 ghế bằng DynamoDB TransactWriteItems, tất cả hoặc không ghế nào |
| SEAT-09 | 2 | P0 | S5 `GET /holds/{holdId}`, kiểm tra ownership; thống nhất cách Order validate hold |
| SEAT-10 | 2 | P0 | S6 `DELETE /holds/{holdId}`, nhả đúng hold và xử lý retry an toàn |
| SEAT-11 | 2 | P0 | Counter 4 ghế/user/event trong cùng transaction, không vượt giới hạn khi request đồng thời |
| SEAT-12 | 3 | P0 | Scheduler tự nhả hold quá hạn; TTL chỉ dọn dữ liệu, không thay Scheduler |
| SEAT-13 | 3 | P0 | DynamoDB Streams → SeatChanged, revision tăng dần, bỏ item counter |
| SEAT-14 | 3 | P0 | Xử lý OrderPaid/OrderFailed; Confirm Sale nếu nhóm duyệt; không bán/nhả sai ghế |
| SEAT-15 | 3 | P0 | Cross-account EventBridge và HoldExpired sang Order; có test gửi/nhận và retry |
| SEAT-16 | 4 | P1 | S7–S9 Admin Event APIs; kiểm tra group organizers |
| SEAT-17 | 4 | P1 | SQS xử lý hold và HoldProcessed; thống nhất chuyển S4 từ 201 sang 202 |
| SEAT-18 | 5 | P1 | S10 Virtual Waiting Room, cấp/kiểm tra queue token |
| SEAT-19 | 5 | P1 | WAF và rate limiting theo nhu cầu và ngân sách |
| SEAT-20 | 5 | P1 | OrderCancelled: chỉ nhả ghế khi hủy hợp lệ, không xử lý trùng |
| SEAT-21 | 6 | P0 | Concurrency/load test bằng k6, ghi latency/error/throttling và số double booking |
| SEAT-22 | 6 | P0 | Tài liệu Seat: deploy, schema, API, event, vận hành, cleanup và kết quả test |

Trạng thái code từng nhóm task: xem [plan-alignment.md](plan-alignment.md).
Thiết kế transaction: xem [seat-database.md](seat-database.md).

## 6. Toàn bộ task của Khôi — 24 task

| ID | Tuần | Ưu tiên | Task / kết quả cần bàn giao |
| --- | --- | --- | --- |
| ORDER-01 | 1 | P0 | Setup `order-service/` với `src/`, `infra/`, `tests/`; project C# Lambda build được |
| ORDER-02 | 1 | P0 | Thiết kế Orders/Tickets và Vouchers dự kiến; chốt access patterns, PK/SK/GSI |
| ORDER-03 | 1 | P0 | Tạo Orders/Tickets và dữ liệu test; Vouchers triển khai khi làm P1 |
| ORDER-04 | 1 | P0 | REST API Gateway, Cognito authorizer dùng pool Minh, ownership và CORS |
| ORDER-05 | 2 | P0 | O1 `POST /orders`: tạo PENDING từ hold hợp lệ; một hold chỉ gắn một order |
| ORDER-06 | 2 | P0 | Seat client xác thực hold: chủ, giá, ghế, trạng thái, expiresAt; test timeout/lỗi |
| ORDER-07 | 2 | P0 | O2 `POST /orders/{orderId}/pay`: nhận payment, trả 202, khởi động workflow an toàn |
| ORDER-08 | 2 | P0 | Idempotency-Key và conditional state transition; không tạo payment/workflow trùng |
| ORDER-09 | 2 | P0 | Step Functions thanh toán giả lập; Confirm Sale/recovery nếu nhóm duyệt |
| ORDER-10 | 2 | P0 | O3 `GET /orders/{orderId}`: đúng owner mới xem được, trả trạng thái rõ ràng |
| ORDER-11 | 2 | P0 | O4 `GET /orders`: chỉ đơn của người đăng nhập; thiết kế GSI và phân trang phù hợp |
| ORDER-12 | 3 | P0 | Tạo QR ticket idempotent và lưu private S3; chỉ phát sau khi xác nhận bán ghế |
| ORDER-13 | 3 | P0 | SES gửi email có retry; email lỗi không đổi PAID thành FAILED hoặc làm mất vé |
| ORDER-14 | 3 | P0 | Publish OrderPaid/OrderFailed theo contract, có version/event ID/occurredAt |
| ORDER-15 | 3 | P0 | Consume HoldExpired idempotent; không làm đơn đã PAID bị rollback bởi event cũ |
| ORDER-16 | 4 | P1 | O5 Cancel và mock refund; thống nhất trạng thái đơn/vé và OrderCancelled |
| ORDER-17 | 4 | P1 | O6–O7 kiểm tra/tạo voucher; admin kiểm tra group organizers |
| ORDER-18 | 5 | P1 | O8 Check-in: cùng một vé chỉ thành công một lần bằng conditional write |
| ORDER-19 | 5 | P1 | O9 Transfer: kiểm tra chủ vé và quy tắc chuyển nhượng đã thống nhất |
| ORDER-20 | 5 | P1 | O10 Sales Dashboard: doanh thu theo sự kiện, phân quyền admin |
| ORDER-21 | 5 | P1 | O11 Ticket Wallet: vé của người đăng nhập |
| ORDER-22 | 5 | P1 | Publish event mở rộng: OrderCancelled, SaleRecorded, TicketCheckedIn |
| ORDER-23 | 6 | P0 | Failure/idempotency test: duplicate/retry, timeout, sát hạn, event sai thứ tự, SES lỗi |
| ORDER-24 | 6 | P0 | Tài liệu Order: deploy, schema, API, workflow, event, cleanup và bằng chứng test |

## 7. Khôi bắt đầu như thế nào?

Làm theo thứ tự này để sớm có phần tích hợp được:

1. **Đọc tài liệu này và contract Seat.** Hiểu `holdId`, thời hạn 10 phút,
   giá lấy từ Seat và danh tính Cognito `sub`.
2. **ORDER-01:** tạo project C# Lambda trong `order-service/src/`, test project
   trong `order-service/tests/`, infrastructure trong `order-service/infra/`.
   Lambda Seat hiện dùng .NET 10; có thể thống nhất cùng phiên bản cho dễ hỗ trợ.
3. **ORDER-02:** liệt kê truy vấn trước khi tạo bảng: lấy đơn theo orderId,
   liệt kê đơn theo user, tìm vé theo đơn/user, chống tạo đơn trùng từ hold.
   Không chỉ copy PK/GSI sơ bộ rồi bổ sung sau khi code đã phụ thuộc vào nó.
4. **Thiết kế Seat client có interface**, có mock để test hold còn hạn/quá hạn,
   sai owner, thay đổi giá, timeout và kết quả không rõ.
5. **ORDER-05, 06, 10, 11:** làm tạo/xem đơn trước, validate hold ở server.
   Không tin userId, giá hoặc trạng thái thanh toán do frontend gửi.
6. **ORDER-07–09:** làm payment idempotency và workflow. Chốt recovery với Thái
   trước khi đánh dấu PAID. Sau đó mới làm QR/email và event ở tuần MVP.

Nếu AWS chưa sẵn sàng, vẫn làm project, nghiệp vụ, contract và unit test local.
Không hardcode account ID, token, credential hoặc URL thật vào source.

## 8. Các điểm phải thống nhất trước khi tích hợp

| Nội dung | Người phối hợp | Kết quả cần ghi lại |
| --- | --- | --- |
| Cognito | Minh + hai BE | User Pool ARN/issuer, App Client ID, ID token, groups buyers/organizers |
| S5 xác thực hold | Thái + Khôi | Order gọi bằng danh tính nào, kiểm tra owner thế nào; không chuyển tiếp token tùy tiện |
| Một hold/một order | Thái + Khôi | Endpoint/điều kiện bind, retry cùng order, từ chối order khác |
| Confirm Sale và recovery | Thái + Khôi | Endpoint IAM SigV4 nếu được duyệt, transaction, timeout và truy vấn kết quả |
| Giá và expiresAt | Thái + Khôi | Seat là nguồn giá/hold; UTC, không dùng đồng hồ frontend để quyết định còn hạn |
| Payment idempotency | Khôi + Minh | Phạm vi/lifetime của key, response khi retry và khi key dùng với payload khác |
| EventBridge | Ba người | Bus ARN, policy/role, source/detail-type, version, event ID, occurredAt và retry/DLQ |
| Realtime | Thái + Minh | SeatChanged/revision, HoldProcessed chỉ đúng user/requestId, reconnect đọc lại đủ trang |
| API lỗi | Ba người | JSON `{ "error": { "code": "...", "message": "..." } }`, HTTP status và error codes |

REST dùng JSON, `Authorization: Bearer <Cognito ID token>`, VND số nguyên,
UTC ISO 8601. CloudFront origin cho CORS phải chính xác. Mọi `/admin/*` kiểm tra
`cognito:groups=organizers`; user thường chỉ xem/sửa tài nguyên thuộc mình.

Trạng thái gốc cần tuân thủ:

- Seat: `AVAILABLE → HELD → SOLD`; chỉ nhả theo lý do và điều kiện hợp lệ.
- Order: `PENDING → PROCESSING → PAID/FAILED`; `PENDING → EXPIRED`;
  `PAID → CANCELLED` khi nghiệp vụ hủy hợp lệ.
- Ticket: `VALID → CHECKED_IN`; các trạng thái thêm cho hủy/chuyển nhượng cần review.

## 9. Những test quan trọng để hai BE nghiệm thu chung

| Test gốc | Người chính / phối hợp | Bằng chứng cần có |
| --- | --- | --- |
| TC01–04 | Thái | 100 request cùng ghế chỉ một thắng; all-or-nothing; không vượt 4 ghế kể cả đồng thời |
| TC05 | Thái | Hold hết 10 phút nhả đúng ghế; Scheduler retry không nhả hold mới |
| TC06–07 | Khôi + Thái | Thành công có SOLD/PAID/vé; thất bại nhả đúng hold |
| TC08–09 | Khôi + Thái | Retry payment/event trùng không tạo payment, order hoặc vé trùng |
| TC10 | Minh + Thái | Reconnect đồng bộ sơ đồ ghế, không bỏ sót trang dữ liệu |
| TC11–12 | Hai BE + Minh | Buyer không gọi admin và không xem đơn/hold của người khác |
| TC13 | Thái + cả nhóm | 500–1.000 user giả lập; không double booking, có số đo latency/error/throttling |
| TC14–15 | Hai BE | Payment sát hạn và event sai thứ tự không bán trùng hoặc rollback SOLD/PAID |
| TC16 | Khôi | Check-in cùng vé đồng thời chỉ một request thành công |
| TC17 | Khôi | SES lỗi vẫn giữ PAID và vé; retry email không phát vé trùng |

Dùng xUnit cho test C#, Postman cho API và k6 cho tải theo kế hoạch nhóm.
Các runner console đang có trong repo là kiểm tra local ban đầu, chưa thay thế
suite tích hợp hoặc load test thật. Không ghi TC01–17 là Pass chỉ vì mock/RAM pass.

## 10. Làm việc bằng Git để không lệch code

- Repo chung: `FlashTicket_Backend`. Thái làm trên `thai`, Khôi làm trên `khoi`
  theo thống nhất hiện tại. Nhánh tích hợp là `dev`; `main` dành cho bản ổn định.
- **Code nền hiện ở `thai`, chưa merge vào `dev`.** Nếu Khôi chỉ pull `dev` sẽ
  chưa thấy code này. Cần review PR `thai → dev`, merge rồi cập nhật `dev` vào
  `khoi`. Nếu cần xem ngay, mở nhánh `thai` trên GitHub; không ghi đè thư mục thủ công.
- Khôi chủ yếu sửa `order-service/`; Thái chủ yếu sửa `seat-service/`.
  `contracts/` và cấu hình gốc như NuGet cần báo nhau trước khi thay đổi.
- Trước đợt làm mới: fetch/pull, kiểm tra nhánh và nhận các thay đổi tích hợp
  từ `dev`. Không force push để xử lý conflict.
- Mỗi task tạo PR vào `dev`, ghi mã task và bằng chứng test. Review chéo giữa
  hai BE; thay đổi contract phải có Minh tham gia review.
- Mỗi service cần pipeline build/test/deploy độc lập với path filters. Hiện
  repo chưa có pipeline này; không coi push code là đã deploy.

## 11. Khi nào được ghi task là hoàn thành?

- Code đúng phạm vi, build/test phù hợp đã đạt; có cách chạy hoặc test lại.
- API/event/schema liên quan đã được review, không tự đổi contract của người khác.
- Nếu task yêu cầu AWS: đã chạy trên AWS và có bằng chứng, không chỉ template.
- Có PR, reviewer và Evidence/PR trong tracker; trạng thái phản ánh đúng kết quả.
- Không đưa credential vào repo. Log không chứa token; dùng quyền tối thiểu
  cho Lambda. Theo dõi chi phí, log retention 7 ngày và dọn tài nguyên sau test.

## 12. File nên đọc tiếp

- [README repo](../README.md): cách chạy và phân biệt API RAM/AWS foundation.
- [Plan alignment](plan-alignment.md): phần hiện có so với task Seat.
- [Seat database](seat-database.md): access patterns và transaction design.
- [Seat OpenAPI](../contracts/seat.openapi.yaml): contract nháp; S4–S6 chưa mở trên AWS.
- [Seat infrastructure](../seat-service/infra/README.md): tham số từ Minh, build/deploy/seed/cleanup.
- [Order Service](../order-service/README.md): vị trí Khôi bổ sung project.
