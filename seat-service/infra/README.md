# Seat infrastructure — Mumbai

> Cập nhật 2026-12-25: stack `flashticket-seat-integration-dev` (`integration.yaml`) chạy SEAT-12 Scheduler, Confirm Sale và HoldExpired/SeatChanged trên AWS, không cần Lambda. Xem [contract](../../contracts/events-and-internal.md).

Seat Service của Thái dùng **Mumbai (`ap-south-1`)** theo quyết định trong chat,
vì tài khoản Project được AWS gán region này. Kế hoạch Google Docs ban đầu là
Singapore; frontend/Cognito của Minh vẫn ghi Singapore, chưa đổi theo backend.

## Hai stack độc lập

| Template | Stack dev | Phạm vi |
| --- | --- | --- |
| `data.yaml` | `flashticket-seat-data-dev` | Ba bảng Events/Seats/Holds on-demand, Seats stream, Holds TTL và exports |
| `template.yaml` | `flashticket-seat-dev` | Lambda .NET 10, REST S1–S6, Cognito authorizer, CORS, log retention 7 ngày |

API import tên/ARN của bảng từ data stack bằng tham số `DataStackName`.
Không tạo bảng lần hai khi deploy API. Data stack không phụ thuộc Cognito,
CloudFront, Lambda, API Gateway hoặc tài khoản của người khác.

Kết quả AWS thực tế nằm ở [aws-data-deployment.md](../../docs/aws-data-deployment.md).
Thông tin xuất từ stack không chứa access key, token hoặc mật khẩu.

## Kiểm tra trước khi chạy

- Dùng profile `flashticket-seat`, xác nhận Account ID đúng tài khoản Thái.
- Đặt region `ap-south-1`; đổi region CLI không tự mở quyền region khác.
- SAM CLI hỗ trợ dotnet10, .NET SDK 10; network NuGet cho lần restore đầu.
- Template dev có thể dùng credit/phát sinh phí theo mức sử dụng. API throttle
  và concurrency không phải giới hạn hóa đơn.

```powershell
aws login --profile flashticket-seat
aws sts get-caller-identity --profile flashticket-seat
aws configure set region ap-south-1 --profile flashticket-seat
sam validate --lint --template-file seat-service/infra/data.yaml --region ap-south-1
sam validate --lint --template-file seat-service/infra/template.yaml --region ap-south-1
```

## Tạo/cập nhật data stack và seed

Script buộc xác nhận account trước khi deploy; dùng Account ID thật của Thái:

```powershell
pwsh -File seat-service/scripts/deploy-data.ps1 -ExpectedAccountId '<account-id-cua-Thai>'
```

Các output có tên/ARN của bảng và stream. Truy vấn lại bằng:

```powershell
aws cloudformation describe-stacks --stack-name flashticket-seat-data-dev --profile flashticket-seat --region ap-south-1 --query 'Stacks[0].Outputs'
```

Chỉ định tên bảng output khi chạy seed:

```powershell
pwsh -File seat-service/scripts/seed.ps1 -EventsTable '<EventsTableName>' -SeatsTable '<SeatsTableName>' -AwsProfile flashticket-seat -Region ap-south-1
```

Seed tạo `evt_01` và A01–A20, giá 250.000 VND/ghế. Conditional put bỏ qua item
đã có, không reset ghế HELD/SOLD. Không seed hold. TTL `ttl` chỉ ghi cho hold
đã terminal; TTL không tự nhả ghế sau 10 phút.

## API deployment — vẫn chờ tích hợp

Nhận từ Minh: User Pool ARN, App Client ID và CloudFront origin. Repo frontend
chưa có các ID thật; React chưa có auth/API client. Không tạo pool thay Minh.
Tích hợp pool Singapore với API Mumbai phải được kiểm chứng với quyền của
loại tài khoản Project; không mặc định đã hoạt động chỉ vì ARN hợp lệ.

```powershell
dotnet build seat-service/src/SeatService.Lambda
dotnet run --project seat-service/tests/SeatService.Lambda.Checks
sam build --template-file seat-service/infra/template.yaml
sam deploy --guided --template-file .aws-sam/build/template.yaml --profile flashticket-seat --region ap-south-1
```

Chọn stack `flashticket-seat-dev`, DataStackName=`flashticket-seat-data-dev`,
Stage=dev, Owner=thai và ba tham số thật từ Minh. CloudFront origin không có `/`
cuối hoặc wildcard. Lambda đọc ba bảng; ghi Seats/Holds và condition-check Events chỉ trong transaction.
Không cấp DeleteItem cho Lambda; fixture cleanup dùng profile test riêng.
GET route có Cognito authorizer; handler yêu cầu ID token đúng app client.

Reserved concurrency 2 và API throttle 5 req/s, burst 10 chỉ dùng dev. Nếu quota
tài khoản không đủ, kiểm tra trước khi đổi cấu hình; không tự nâng Paid Plan.
Không deploy API RAM hoặc chấp nhận `X-User-Id` trên AWS.

## Kiểm chứng còn phải làm

- Lambda đọc DynamoDB thật và qua các trang dữ liệu; một trang rỗng có nextToken
  không có nghĩa đã hết dữ liệu.
- Token thật của Minh: đúng/khác app client, hết hạn, thiếu token, CORS/preflight.
- S4–S6/ownership/quota đã có test SDK trực tiếp DynamoDB; còn deploy API và kiểm tra Cognito thật.
  Xem `../../docs/seat-holds.md` và runner `check-holds.ps1` để chạy lại có chủ đích.
- Scheduler, Streams consumer, EventBridge và luồng Order chưa được deploy.

## Cleanup có chủ đích

Nếu expiry stack đã deploy thành công, dừng tạo hold, kiểm tra/dọn các schedule còn chờ và xóa expiry stack trước data stack. API stack cũng import data exports nên cần xóa trước data stack. Không chạy các lệnh này khi vẫn đang dùng dữ liệu:

Nếu API stack đã deploy:

```powershell
sam delete --stack-name flashticket-seat-dev --profile flashticket-seat --region ap-south-1
aws cloudformation delete-stack --stack-name flashticket-seat-data-dev --profile flashticket-seat --region ap-south-1
```

Không chạy cleanup khi còn cần dữ liệu: template dev xóa bảng cùng stack.
Kiểm tra đúng account/stack và sao lưu trước khi xác nhận. Nếu chưa deploy API,
không cần chạy lệnh xóa API stack.
