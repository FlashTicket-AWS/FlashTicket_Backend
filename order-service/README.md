# Order Service

Thái tiếp quản implementation BE2 theo yêu cầu trong phiên làm việc này.
Hiện có Lambda C# .NET 10 cho O1 tạo đơn, O3 xem đơn, O4 liệt kê đơn, dùng
DynamoDB và Seat API HTTPS thật. Không có fallback dữ liệu mẫu trong runtime.

Đọc [hướng dẫn và giới hạn tích hợp](../docs/order-service.md),
[contract Order](../contracts/order-api.md) và [task BE](../docs/BE_TASKS.md).

```powershell
dotnet run --project order-service/tests/OrderService.Checks
sam build --template-file order-service/infra/template.yaml --build-dir .aws-sam/order-build
```

Chưa deploy API khi Lambda bị chặn; cần Cognito/Seat URL thật. Chưa có payment,
QR/email hoặc trạng thái PAID. Không coi tạo PENDING là đã bind hoặc bán ghế.
