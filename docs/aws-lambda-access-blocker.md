# AWS Lambda access — lỗi cần Support kiểm tra

## Quan sát đã xác nhận

Account `343777948762`, region Mumbai `ap-south-1`, phiên `AccountFullAccessRole`.
Không chia sẻ access key, mật khẩu hoặc mã MFA trong báo cáo này.

- DynamoDB và CloudFormation data stack hoạt động, seed/readback đạt.
- Scheduler ListScheduleGroups hoạt động.
- IAM role, SQS queue và log group của stack expiry đã được tạo trong lúc deploy,
  sau đó CloudFormation rollback và xóa chúng.
- Lambda CreateFunction bị 403 AccessDeniedException.
- Lambda GetAccountSettings và ListFunctions cũng bị 403, message `None`.
- HeadObject của artifact S3 trong cùng region đọc được.
- Chưa xác định được policy/hạn chế tài khoản cụ thể gây lỗi. Không kết luận
  phải nâng Paid Plan, đổi runtime hoặc tạo IAM user khác.

Evidence: [scheduler-deployment.json](evidence/scheduler-deployment.json).
CloudFormation stack lỗi: `flashticket-seat-expiry-dev` (ROLLBACK_COMPLETE).
Request ID CreateFunction: `dda89ea9-2fb5-4b84-bd61-5b1e6c3cf678`.
Timestamp từ stack event: `2026-12-24T07:47:28.42+07:00`.

## Nội dung có thể bổ sung vào case Support hiện có

```text
Subject: Lambda access denied in Mumbai on my Free Plan project

Hello AWS Support,

In account 343777948762, region ap-south-1 (Mumbai), I can use DynamoDB and
CloudFormation and read my deployment artifact in S3. I am using the project
AccountFullAccessRole through aws login.

Lambda GetAccountSettings and ListFunctions return HTTP 403 AccessDeniedException
with message None. CloudFormation CreateFunction for my expiry worker also
returns HTTP 403 AccessDeniedException.

Failed stack: flashticket-seat-expiry-dev (ROLLBACK_COMPLETE)
CreateFunction request ID: dda89ea9-2fb5-4b84-bd61-5b1e6c3cf678
Stack event timestamp: 2026-12-24T07:47:28.42+07:00

Please identify the policy or account/service restriction causing these denials
and tell me what verification or supported permission changes are required.
I want to remain on the Free Plan. Please do not upgrade my plan.

Thank you.
```

Chưa gửi thông tin này cho Support thay người dùng. Chỉ chủ tài khoản nên gửi
qua kênh AWS Support đã đăng nhập; không đính kèm credential hoặc giấy tờ ở GitHub.

## Bổ sung khi tiếp quản Order

CloudFormation tạo bảng Orders mới cũng thất bại với thông báo `The security token included in the request is invalid`. Stack `flashticket-order-data-dev` đã ROLLBACK_COMPLETE, chưa có physical table. STS và DynamoDB ListTables trực tiếp vẫn đọc được. Chưa kết luận lỗi này cùng nguyên nhân với Lambda 403; không đổi gói hoặc sửa quyền dựa trên phỏng đoán. Xem [evidence Order](evidence/order-data-deployment.json).

Có thể bổ sung vào case hiện có:

> In addition, CloudFormation failed to create OrdersTable in stack flashticket-order-data-dev, ap-south-1, with the message: The security token included in the request is invalid. Direct STS GetCallerIdentity and DynamoDB ListTables using the same CLI profile still succeed. Please investigate the delegated CloudFormation request as well. I want to remain on the Free Plan.
