# Đối chiếu implementation với kế hoạch nhóm

Nguồn chính:

- [Project Overview & Team Roadmap](https://docs.google.com/document/d/15-OYCWVdJzZxp5ctxey5_kgHh6BdCqik6pKqjw7Wnq0/edit)
- [Master Task Tracker](https://docs.google.com/spreadsheets/d/12U1t1MAigxflB5CzBZEU0oQrdyiFN0kcmKQ8edlbtys/edit)

Tài liệu này ghi tiến độ code trong repo; không thay đổi trạng thái trên Google
Sheets và không coi kiểm tra local là nghiệm thu AWS.

## Phân công được giữ nguyên

Thái phụ trách `seat-service/`, Khôi phụ trách `order-service/`. Cognito, frontend
và WebSocket do Minh quản lý. Mỗi người dùng tài khoản riêng; không đọc/ghi
database của tài khoản khác. Các service chỉ giao tiếp bằng API hoặc EventBridge.

| Task | Đã chuẩn bị trong repo | Còn phải làm/kiểm chứng |
| --- | --- | --- |
| SEAT-01 | Lambda C# .NET 10 riêng; giữ API RAM làm công cụ local | SAM build và deploy trên AWS thật |
| SEAT-02 | Access patterns, key, schema và transaction design trong `seat-database.md` | Nhóm duyệt counter, bind order và recovery |
| SEAT-03 | Data stack ở Mumbai đã UPDATE_COMPLETE; seed và readback 1 event/20 ghế đã đạt trên AWS | Evidence tại aws-data-deployment.md; chưa coi đây là test hold transaction |
| SEAT-04 | REST API Gateway, Cognito authorizer mặc định, CORS exact origin | Nhận User Pool ARN, App Client ID, CloudFront origin của Minh; test token thật |
| SEAT-05–07 | Lambda S1–S3 dùng DynamoDB SDK, có phân trang | Test dữ liệu thật, IAM và latency trên AWS |
| SEAT-08–11 | Transaction DynamoDB + handler S4–S6 đã implement; test 100 request/4 process và quota đã đạt | Review contract/counter trước tích hợp Order, deploy API và test Cognito thật |
| SEAT-12 | Scheduler chạy thật bằng Step Functions + Pipes; TC05 đạt trên AWS | Bản Lambda C# chờ AWS mở; xem [seat-scheduler.md](seat-scheduler.md) |
| SEAT-13–15 | SeatChanged/HoldExpired qua Pipes, bind/Confirm Sale/release qua IAM đã chạy; xem [contract](../contracts/events-and-internal.md) | Realtime consumer (Minh), cross-account khi tách account, Khôi review |
| SEAT-16–20 | Chưa làm | P1 sau khi MVP đạt yêu cầu |
| SEAT-21–22 | Có hướng dẫn/test local | Load test, tài liệu kết quả AWS và review |

## Những quyết định chưa tự chốt thay nhóm

- Confirm Sale nội bộ và recovery là đề xuất trong Docs, chưa mở endpoint.
- Counter 4 ghế đã có implementation và DB test trong nhánh Thái; vẫn cần nhóm review.
  Một hold/một order, Confirm Sale và GSI chưa tự chốt thay nhóm.
- Code/SAM đã khai báo S1–S6; chưa deploy Lambda/API. Không deploy store RAM hoặc nhận `X-User-Id`.
- S4 đồng bộ 201 trong giai đoạn đầu; SQS/202 thuộc giai đoạn sau.
- Không đánh dấu OrderPaid là đã bán ghế nếu chưa giải quyết race với hết hạn.

## Các thay đổi theo tình hình thực tế

- Dùng nhánh `thai`, nhánh tích hợp `dev` theo thống nhất trong chat; bản Docs
  ban đầu dùng `develop` và feature branches.
- Lambda mới dùng .NET 10; API/test RAM cũ vẫn .NET 8. Docs chỉ yêu cầu C# .NET,
  không khóa phiên bản. [Runtime được AWS hỗ trợ](https://docs.aws.amazon.com/lambda/latest/dg/lambda-runtimes.html).
- Không tự tạo User Pool thay Minh, không dùng wildcard CORS để lách tích hợp.
- Thái đã chọn Mumbai (`ap-south-1`) theo region được AWS gán cho Project. Data stack
  đã tạo/seed thành công bằng thao tác được AWS cấp quyền. Lambda/API chưa deploy;
  banner Settings và quyền dịch vụ khác chưa được kết luận đã khôi phục hoàn toàn.
- Frontend/Cognito của Minh vẫn ghi Singapore; xem `frontend-integration.md` trước khi tích hợp.

## Cập nhật phần Order do Thái tiếp quản

O1/O3/O4 đã có code Lambda, DynamoDB transaction chống trùng hold/order, client Seat HTTPS, ownership và GSI pagination. 8 kiểm tra local và SAM build đạt. CloudFormation tạo bảng Orders lỗi security token, rollback hoàn tất; chưa có API hoặc database Order hoạt động, chưa nghiệm thu Seat/Cognito. Payment, QR/email và bind/Confirm Sale còn phải triển khai/duyệt. Xem [Order Service](order-service.md).
