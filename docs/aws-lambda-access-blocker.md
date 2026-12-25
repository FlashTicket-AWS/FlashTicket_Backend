# AWS account restrictions — nguyên nhân đã xác định

Account `343777948762`, Mumbai `ap-south-1`, phiên `AccountFullAccessRole` (`aws login`).
Kiểm tra lại ngày 2026-12-25. Không chia sẻ access key, mật khẩu hoặc mã MFA.

## 1. Compute bị chặn ở mức account (chưa tự xử lý được)

| Dịch vụ | Kết quả |
| --- | --- |
| Lambda GetAccountSettings/ListFunctions/CreateFunction | 403 `AccessDeniedException`, message `None`; một IAM role mới có quyền Lambda cũng bị 403 |
| ECS RunTask (Fargate) | `BlockedException: Your account is currently blocked.` |
| EC2 RunInstances | `Blocked: This account is currently blocked and not recognized as a valid account.` (DryRun vẫn báo "would have succeeded") |
| App Runner | Explicit deny của SCP tổ chức `p-1v9jffnh` |

Thông báo của EC2 cho thấy đây là chặn theo **xác minh tài khoản** (account verification), không phải do thiếu IAM policy.
Thêm quyền IAM hoặc tạo user khác không giải quyết được; chỉ AWS Support mở được.

Vẫn hoạt động: DynamoDB, S3, SQS, SNS, Step Functions (Standard/Express), EventBridge
(bus, rule, Pipes, Scheduler), IAM, CloudWatch Logs, SES (sandbox), CloudFormation (qua service role).
Toàn bộ workflow Seat/Order đã được làm trên các dịch vụ này; xem [order-service.md](order-service.md).

Nội dung gửi Support (chủ tài khoản tự gửi, chọn **Account and billing → Account verification**):

```text
Subject: Account blocked for compute services in ap-south-1 (account verification)
Hello AWS Support,
In account 343777948762 (ap-south-1), EC2 RunInstances returns "This account is currently blocked
and not recognized as a valid account", ECS RunTask returns "Your account is currently blocked",
and Lambda GetAccountSettings / ListFunctions / CreateFunction return 403 AccessDeniedException.
DynamoDB, S3, Step Functions and EventBridge work normally.
Failed Lambda request ID: dda89ea9-2fb5-4b84-bd61-5b1e6c3cf678 (2026-12-24T07:47:28+07:00).
Please tell me what verification is required to unblock the account. I want to remain on the Free Plan.
Thank you.
```

## 2. CloudFormation "security token is invalid" — đã xử lý

Mọi resource (DynamoDB, SQS...) đều lỗi khi CloudFormation dùng token `aws login` được chuyển tiếp,
còn gọi API trực tiếp thì chạy được. Đã xử lý bằng service role `deploy/flashticket-cfn-deploy`
([cfn-deploy-role.ps1](../infra/cfn-deploy-role.ps1)). Role chỉ quản lý tài nguyên có tiền tố `flashticket-`.
Mọi stack deploy qua [deploy-stack.ps1](../infra/deploy-stack.ps1). Bảng Orders đã được tạo thành công theo cách này.

Lưu ý: role này có thể tạo IAM role `flashticket-*` với inline policy bất kỳ. Chỉ chủ account nên deploy bằng role này.
