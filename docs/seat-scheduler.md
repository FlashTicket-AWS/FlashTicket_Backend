# SEAT-12 — tự nhả hold bằng EventBridge Scheduler

> **Cập nhật 2026-12-25: SEAT-12 đã chạy thật.** Bản không cần Lambda nằm trong stack
> `flashticket-seat-integration-dev`: Holds Stream → Pipe → `seat-schedule-expiry` (Express)
> → Scheduler `expire-<holdId>` → `seat-release-hold` (mode EXPIRE). TC05 đã đạt trên AWS:
> hold được nhả 28 giây sau deadline, order PENDING thành EXPIRED, hold SOLD không bị đụng tới
> ([evidence](evidence/order-e2e-aws.json)). Phần dưới mô tả bản Lambda C# (`expiry.yaml`).
> Bản này vẫn bị chặn và **không được deploy cùng** stack integration (`deploy-expiry.ps1` đã chặn việc này).

## Trạng thái: code đã chuẩn bị, deployment bị chặn

- Data stack đã UPDATE_COMPLETE: Holds Stream NEW_AND_OLD_IMAGES được bật tại
  chỗ, không thay thế bảng hoặc xóa dữ liệu.
- Đã viết worker nhả ghế, registrar nhận Holds Stream, template chạy nền riêng,
  retry và failure queues. SAM lint/build đã đạt.
- 7 kiểm tra expiry local và 10 kiểm tra handler hiện tại đã đạt.
- **Tạo Lambda trên AWS bị 403 AccessDeniedException.** Expiry stack rollback
  hoàn tất, các resource đã tạo trong stack được CloudFormation xóa.
- Chưa có Scheduler/worker chạy thật; chưa chạy thử 10 phút trên AWS. SEAT-12
  chưa được coi là hoàn thành. API S1–S6 vẫn chưa deploy.

Evidence: [scheduler-deployment.json](evidence/scheduler-deployment.json).
Thông tin gửi Support: [aws-lambda-access-blocker.md](aws-lambda-access-blocker.md).
Data stack và 20 ghế demo được giữ nguyên. SAM đã tạo bucket artifact riêng
`aws-sam-cli-managed-default-samclisourcebucket-mbpxmbhjar8f`; bucket/managed stack
này còn để lưu gói build, không phải worker đang hoạt động.

## Luồng đã implement

1. Transaction ghi hold HELD vào Holds, cùng lúc với ghế và counter.
2. Holds Stream phát INSERT; registrar kiểm tra canonical hold vẫn HELD, đúng
   eventId/expiresAt và chưa bound order.
3. Registrar tạo one-time schedule `expire-<holdId>` trong group riêng. Tên ổn định,
   callback trùng chỉ chấp nhận schedule có target/payload/retry policy đúng.
4. Scheduler gọi Lambda expiry. Worker đối chiếu deadline payload với hold hiện
   tại, kiểm tra expiresAt đã đến và dùng transaction nhả ghế/giảm counter.
5. RELEASED/EXPIRED, hold cũ, deadline khác và hold đã bound order không nhả lại
   ghế. Callback retry không giảm counter hai lần hoặc nhả lượt giữ mới.
6. Schedule đặt ActionAfterCompletion=DELETE, flexible window OFF. Nếu stream
   đến trễ, tạo lịch tương lai gần nhưng vẫn giữ expiresAt gốc để worker kiểm tra.

Không tạo lịch trực tiếp trong HTTP CreateHold: dữ liệu hold đã commit là nguồn
để registrar xử lý lại khi gặp lỗi. Stream có retention giới hạn; không tuyên bố
đây là giao dịch nguyên tử giữa DynamoDB và Scheduler hay recovery vô thời hạn.

## Độ chính xác và xử lý lỗi

Scheduler có độ chính xác 60 giây, không bảo đảm nhả đúng từng mili giây ở mốc
10 phút. Worker không nhả trước expiresAt; lỗi, throttle hoặc retry có thể làm
nhả trễ hơn. API vẫn phải dùng deadline server để quyết định hold còn hạn.
[AWS schedule precision](https://docs.aws.amazon.com/scheduler/latest/UserGuide/schedule-types.html).

- Stream registrar: partial batch response, tối đa 5 retry và tuổi record 1 giờ;
  record lỗi được chuyển sang RegistrationFailures.
- Scheduler delivery: tối đa 3 retry, tuổi event 1 giờ, ExpiryFailures làm DLQ.
- Lambda async execution: tối đa 2 retry, tuổi event 1 giờ; failure destination
  cũng là ExpiryFailures. Delivery thành công không đồng nghĩa code Lambda đã chạy thành công.
- SQS stream failure destination có thể chỉ chứa metadata; cần điều tra stream
  trong retention hoặc đọc canonical hold để phục hồi. Không coi DLQ là tác vụ
  tự động sửa lỗi. Chưa có consumer DLQ, alarm hoặc thông báo email.
- Nếu worker được gọi sớm, nó báo lỗi để có thể retry thay vì nhả trước hạn.
- TTL vẫn chỉ phục vụ retention. Không dùng TTL để nhả ghế.

## Phân tách hạ tầng

| Stack/template | Phạm vi |
| --- | --- |
| `flashticket-seat-data-dev` / `data.yaml` | Ba bảng, Seats/Holds Streams và exports; đã chạy trên AWS |
| `flashticket-seat-expiry-dev` / `expiry.yaml` | Hai Lambda, ba role tối thiểu, group Scheduler, hai SQS queue, log 7 ngày; hiện rollback |
| `flashticket-seat-dev` / `template.yaml` | API có Cognito/CORS; chưa deploy |

Worker chỉ được đọc Holds và update Holds/Seats trong TransactWriteItems.
Registrar chỉ đọc Holds/stream và tạo/đọc schedule `expire-*` trong group riêng;
PassRole chỉ tới role invoke Scheduler đã định. Role Scheduler chỉ gọi worker
expiry và gửi đúng failure queue. Không thêm AdministratorAccess hoặc sửa SCP.

## Chạy local

```powershell
dotnet run --project seat-service/tests/SeatService.ExpiryChecks
dotnet run --project seat-service/tests/SeatService.Lambda.Checks
sam validate --lint --template-file seat-service/infra/expiry.yaml --region ap-south-1
sam build --template-file seat-service/infra/expiry.yaml --build-dir .aws-sam/expiry-build
```

Hai worker dùng chung assembly SeatService.Lambda nhưng handler riêng. Không
khởi động API, không cần Cognito hoặc CloudFront để build/deploy stack expiry.
Giữ thư mục build expiry riêng để không nhầm với artifact của API.

## Sau khi AWS mở quyền Lambda

```powershell
aws login --profile flashticket-seat
pwsh -File seat-service/scripts/deploy-expiry.ps1 -ExpectedAccountId 343777948762 -RemoveFailedStack
```

Script kiểm tra account, quyền đọc Lambda và export HoldsStreamArn trước khi
deploy. `-RemoveFailedStack` chỉ xóa metadata stack ROLLBACK_COMPLETE khi mọi
resource được liệt kê đã DELETE_COMPLETE. Không xóa data stack hoặc artifact bucket.
Quyền đọc Lambda được mở chưa tự chứng minh CreateFunction đã được cho phép;
nếu tạo tiếp bị từ chối thì giữ nguyên lỗi và làm việc với Support.

## Bộ nghiệm thu AWS đã chuẩn bị nhưng CHƯA CHẠY

```powershell
pwsh -File seat-service/scripts/check-scheduler.ps1 -ExpectedAccountId 343777948762 -AllowAwsWrites
```

Runner dự kiến mất khoảng 10–13 phút và dùng AWS capacity:

- Tạo event `evt_sched_<runId>` riêng, dùng code CreateHold thật cho một hold 600 giây.
- Chờ stream tự tạo schedule; không gọi registrar thủ công để tạo lịch đầu tiên.
- Có fixture tăng tốc riêng để kiểm tra callback/retry trong lúc chờ hold thật.
- Đọc raw DynamoDB để quan sát hết hạn, không gọi Get/Release làm thay worker.
- Kiểm tra early invoke, duplicate registration, old callback, deadline mismatch,
  released/order-bound hold, counter và ActionAfterCompletion=DELETE.
- Kiểm tra hàng đợi lỗi rồi xóa riêng fixture/jobs của run đó.

Không ghi bộ test này là Pass cho đến khi có evidence chạy thành công. Nếu test
bị dừng cưỡng bức, giữ file state trong `.aws-sam/scheduler-test-*` để dọn đúng
fixture. Không xóa cả bảng hoặc sửa ghế demo để xử lý lỗi test.

## Phần vẫn cần phối hợp

Hold bound order đang được bảo vệ, không tự hoàn tiền hoặc nhả. Contract
HoldExpired sang Order/Confirm Sale và các tình huống payment sát hạn vẫn chờ
Khôi/thống nhất nhóm; chưa được SEAT-12 này tự giải quyết.
