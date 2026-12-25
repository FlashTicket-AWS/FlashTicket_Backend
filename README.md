# FlashTicket_Backend
Scalable serverless backend for high-concurrency ticket booking, featuring Seat and Order Services built with C# .NET, AWS Lambda, DynamoDB, API Gateway, SQS, EventBridge, and Step Functions.

**Thái và Khôi bắt đầu tại [phân công Backend — 46 task](docs/BE_TASKS.md).**

**Cập nhật 2026-12-25:** luồng hold → order → pay → SOLD/PAID → vé (DynamoDB + S3 private) → OrderPaid, decline → nhả đúng hold, và Scheduler hết hạn → HoldExpired → order EXPIRED đều đã chạy thật trên AWS, 5/5 check E2E ([evidence](docs/evidence/order-e2e-aws.json)). Cách làm là dùng Step Functions + EventBridge vì account đang bị chặn Lambda/ECS/EC2 ([nguyên nhân](docs/aws-lambda-access-blocker.md)). API Gateway + Cognito vẫn chờ AWS mở compute và thông số của Minh.

Xem [Order Service](docs/order-service.md) và [contract event/internal](contracts/events-and-internal.md).

Kết quả mới: [AWS data ở Mumbai](docs/aws-data-deployment.md) và [đối chiếu frontend của Minh](docs/frontend-integration.md).

## Phần AWS foundation theo kế hoạch nhóm

Nguồn công việc là Google Docs và Master Task Tracker đã thống nhất.
Xem [đối chiếu task](docs/plan-alignment.md), [thiết kế DynamoDB](docs/seat-database.md),
[OpenAPI nháp để review](contracts/seat.openapi.yaml) và [hướng dẫn hạ tầng](seat-service/infra/README.md).

Đã thêm Lambda C# .NET 10 đọc DynamoDB, template SAM cho Events/Seats/Holds,
REST API S1–S6 có Cognito authorizer/CORS, seed conditional và kiểm tra Lambda.
Đã tạo data stack ở Mumbai (`ap-south-1`) và xác minh 1 event/20 ghế trên AWS.
Lambda/API và authorizer chưa deploy hoặc kiểm chứng trên AWS thật.
S4–S6 đã có code transaction và test DynamoDB thật; chưa có endpoint AWS được deploy.
Xem [giữ/nhả ghế và bằng chứng 100-request race](docs/seat-holds.md).
Confirm Sale/recovery vẫn chờ nhóm duyệt. Không thay thế User Pool của Minh.

```powershell
dotnet build seat-service/src/SeatService.Lambda
dotnet run --project seat-service/tests/SeatService.Lambda.Checks
sam validate --lint --template-file seat-service/infra/template.yaml --region ap-south-1
sam build --template-file seat-service/infra/template.yaml
```

Phần phía dưới là API thử nghiệm RAM local, không được deploy lên AWS.

## API thử nghiệm local

Bản khởi đầu cho Thái (Seat Service). Chạy trên máy, không cần tài khoản AWS,
Docker, thẻ thanh toán hoặc package NuGet bên ngoài. Đây chưa phải bản deploy AWS.

## Chạy ngay

Yêu cầu: .NET SDK 8 trở lên và ASP.NET Core runtime 8 (đã có trên máy hiện tại).
Mở terminal tại thư mục repo `FlashTicket_Backend`:

```powershell
dotnet run --project seat-service/src/SeatService.Api --launch-profile local
```

API: http://127.0.0.1:5080 — kiểm tra http://127.0.0.1:5080/health.
Nhấn Ctrl+C để dừng. Mỗi lần khởi động lại sẽ reset toàn bộ dữ liệu mẫu/hold.

```powershell
# Xem sự kiện và ghế
Invoke-RestMethod http://127.0.0.1:5080/events
Invoke-RestMethod http://127.0.0.1:5080/events/evt_01/seats

# Giữ hai ghế bằng user giả lập (chỉ để test local)
$demoHeaders = @{ 'X-User-Id' = 'thai' }
$demoHold = Invoke-RestMethod http://127.0.0.1:5080/events/evt_01/holds `
    -Method Post -Headers $demoHeaders -ContentType 'application/json' `
    -Body '{"seatIds":["A01","A02"]}'
$demoHold

# Xem hold rồi nhả ghế
Invoke-RestMethod "http://127.0.0.1:5080/holds/$($demoHold.holdId)" -Headers $demoHeaders
Invoke-RestMethod "http://127.0.0.1:5080/holds/$($demoHold.holdId)" -Method Delete -Headers $demoHeaders
```

## Kiểm tra nghiệp vụ

```powershell
dotnet run --project seat-service/tests/SeatService.Checks
```

Kiểm tra qua HTTP (PowerShell 7, script tự bật/tắt server ở cổng 15080):

```powershell
dotnet build seat-service/src/SeatService.Api
pwsh -File seat-service/tests/smoke.ps1
```

`NuGet.Config` dùng nguồn nuget.org cho AWS SDK và Lambda packages.
Project RAM không có PackageReference; project Lambda cần restore package khi build lần đầu.

Console runner không dùng test framework bên ngoài; exit code 1 khi lỗi.
Bao gồm: 100 buyer tranh một ghế, giữ nhiều ghế tất cả hoặc không, giới hạn
4 ghế khi request đồng thời, input lỗi, quyền sở hữu hold, hết hạn đúng 10 phút,
nhả trùng và thao tác trên hold cũ không ảnh hưởng hold mới. Đồng hồ giả cho phép
kiểm tra hết hạn ngay, không phải chờ 10 phút. Đây là test trong một process,
không chứng minh khả năng chịu tải hoặc tính đúng của DynamoDB trên AWS.

## Đã làm ở bản RAM local

- S1–S3: danh sách/chi tiết sự kiện và snapshot ghế.
- S4–S6: giữ 1–4 ghế, đọc hold, bỏ giữ; giá lấy từ server, VND số nguyên.
- Tối đa 4 ghế đang giữ/user/event, nguyên tử trong một process bằng lock.
- Giữ 10 phút; worker kiểm tra mỗi giây và mỗi lần đọc/ghi hold hoặc đọc ghế
  cũng xử lý hold đã hết hạn. Revision tăng khi trạng thái ghế thay đổi.
- API kiểm tra chủ hold; lỗi có dạng `{ "error": { "code": "...", "message": "..." } }`.

## Giới hạn bắt buộc phải hiểu

- Dữ liệu lưu RAM, không phải DynamoDB; không chạy nhiều instance.
- `X-User-Id` là danh tính giả lập mà người gọi tự chọn, không phải xác thực.
  Server chỉ nhận client loopback và chỉ khởi động trong Development.
  Không đưa bản này lên AWS hoặc mở ra Internet.
- GET sự kiện/ghế hiện công khai trên local; chưa tích hợp Cognito/CORS cho frontend.
- Order O1/O3/O4 đã có code riêng; chưa có Order API AWS, payment, SOLD, QR, email, WebSocket hoặc Scheduler AWS.
  Giới hạn 4 ghế hiện chỉ đếm HELD; phải bổ sung SOLD khi có confirm sale.
- Confirm Sale/recovery và một hold/một order vẫn cần cả nhóm thống nhất contract.
- Bản này là khung local cho SEAT-01 và nghiệp vụ ban đầu, chưa coi các task AWS
  tương ứng là hoàn tất.

## Cấu trúc và Git

```text
seat-service/src/SeatService.Core/   Nghiệp vụ và store RAM
seat-service/src/SeatService.Api/    HTTP API local
seat-service/tests/SeatService.Checks/
seat-service/src/SeatService.Lambda/ Lambda đọc DynamoDB (S1–S3)
seat-service/infra/                 SAM template và hướng dẫn deploy khi AWS sẵn sàng
order-service/                     Order O1/O3/O4, Thái tiếp quản; chưa deploy
contracts/                         API contract nháp để nhóm review
docs/                              Kế hoạch bước tiếp theo
```

Code starter đã được đặt trong checkout FlashTicket_Backend trên nhánh `thai`.
Code được quản lý trên nhánh `thai`; xem Git history để biết commit đã push. Không commit `bin/` hay `obj/`.
Không commit access key, `.aws/`, sao kê hoặc file credentials.
