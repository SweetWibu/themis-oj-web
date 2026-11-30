# Themis OJ - Web chấm bài lập trình thi đấu qua Radmin VPN

## 1. Tính năng chính
- **Giới hạn mạng Radmin VPN**: Chỉ máy chủ (`localhost`) và các máy nằm chung mạng **Radmin VPN** (`26.0.0.0/8` hoặc các IP/CIDR được cấu hình trong `appsettings.json`) mới truy cập được web. Các IP lạ sẽ bị chặn `403 Forbidden`.
- **Hệ thống tài khoản**: Đăng nhập, đăng xuất, đổi mật khẩu, phân quyền `Admin` và `Thí sinh (Contestant)`.
- **Nộp bài & Kết nối Themis**: Hỗ trợ C++, C, Python, Pascal, Java; dán code trực tiếp hoặc tải file lên. Web tự động xuất file theo chuẩn Themis (`[username][problem].ext` hoặc `username\problem.ext`) và đọc `Logs\*.log` của Themis theo thời gian thực để cập nhật điểm.
- **Xem lại code đã nộp gần nhất**: Lưu và hiển thị đúng mã nguồn đã nộp gần nhất của từng bài tập kèm log chấm chi tiết từ Themis và nút nạp lại vào khung code.
- **Bảng xếp hạng**: Cập nhật tự động theo điểm từ Themis, hỗ trợ xuất file CSV.
- **Quản trị**: Tạo tài khoản đơn lẻ / hàng loạt (`username,password,Họ Tên`), khóa/mở/đổi mật khẩu, thêm/sửa bài tập hoặc quét tự động từ thư mục `Tasks` của Themis.

## 2. Cách chạy & Cấu hình
1. Mở file `start-oj.bat` (hoặc chạy `dotnet run` trong thư mục dự án).
2. Đăng nhập Admin mặc định:
   - Tài khoản: `admin`
   - Mật khẩu: `admin123`
3. Vào tab **Quản trị -> Kết nối Themis & Mạng Radmin** để trỏ đúng 3 thư mục của phần mềm Themis trên máy bạn:
   - `SubmissionsDir`: Thư mục nhận bài của Themis (nơi Themis bật chế độ chấm tự động).
   - `LogsDir`: Thư mục `Logs` nơi Themis xuất kết quả `.log`.
   - `TasksDir`: Thư mục `Tasks` chứa đề & bộ test của Themis.
4. Chia sẻ địa chỉ `http://<IP-Radmin-của-bạn>:5000` (hiển thị ngay trên màn hình console khi khởi động) cho các bạn/học sinh trong cùng phòng Radmin VPN.
   - *Lưu ý Windows Firewall*: Nếu máy khác trong Radmin chưa vào được cổng `5000`, hãy mở PowerShell (Admin) và chạy:
     `New-NetFirewallRule -DisplayName "Themis OJ Port 5000" -Direction Inbound -Protocol TCP -LocalPort 5000 -Action Allow`
