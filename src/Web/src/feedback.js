const messages={
 'restore-staging-failed':['Không chuẩn bị được dữ liệu khôi phục. Kiểm tra dung lượng trống, quyền thư mục và nhật ký Agent trước khi thử lại.','Restore preparation failed. Check free space, folder permissions and Agent logs before retrying.'],
 'unsafe-file-or-archive':['Tệp hoặc ZIP không hợp lệ, hoặc vượt giới hạn.','The file or ZIP is unsafe, invalid, or exceeds the limit.'],
 'io-conflict':['Không thực hiện được thao tác tệp. Kiểm tra đường dẫn, tên đích hoặc tệp đang được sử dụng.','Check the path, existing destination, or file in use.'],
 'file-operation-failed':['Agent không xử lý được yêu cầu tệp. Kiểm tra thư mục gốc IIS và quyền truy cập của Agent.','File operation failed. Check the IIS document root and Agent permissions.'],
 upload_staging_unavailable:['Máy chủ chưa cấu hình thư mục tạm cho tệp lớn (ESC_PANEL_UPLOAD_STAGING_ROOT). Liên hệ quản trị viên.','The server has no staging folder for large uploads (ESC_PANEL_UPLOAD_STAGING_ROOT). Contact your administrator.'],
 upload_staging_full:['Thư mục tạm của máy chủ panel không đủ dung lượng trống. Thử lại sau hoặc liên hệ quản trị viên.','The panel server staging disk has no free space. Try later or contact your administrator.'],
 upload_too_large:['Tệp vượt quá 1 GiB.','The file exceeds 1 GiB.'],
 upload_incomplete:['Tệp chưa được tải lên đầy đủ. Hãy thử tải lại.','The upload is incomplete. Please upload again.'],
 chunk_corrupt:['Dữ liệu bị lỗi khi truyền. Hãy kiểm tra kết nối và tải lại.','Data was corrupted in transit. Check your connection and upload again.'],
 login:['Không đăng nhập được. Kiểm tra tên đăng nhập, mật khẩu và mã xác thực nếu đã bật MFA. Nếu vừa thử nhiều lần, hãy đợi vài phút.','Sign-in failed. Check your username, password and MFA code if enabled. If you tried several times, wait a few minutes.'],
 recovery:['Không đăng nhập được. Kiểm tra tài khoản, mật khẩu và mã khôi phục chưa sử dụng.','Sign-in failed. Check your username, password and an unused recovery code.'],
 mfa:['Không xác minh được tài khoản. Kiểm tra mật khẩu, mã xác thực mới và đăng nhập lại nếu cần.','Verification failed. Check the password, use a fresh code and sign in again if needed.'],
 key:['Không thể xác thực khóa thử nghiệm. Kiểm tra khóa trong phần Công cụ.','Check your development key in Tools.'],
 400:['Dữ liệu chưa hợp lệ. Kiểm tra các trường bắt buộc và định dạng đã nhập.','Check required fields and input formats.'],
 401:['Phiên đăng nhập không còn hợp lệ. Vui lòng đăng nhập lại.','Your session is invalid or expired. Sign in again.'],
 403:['Bạn không có quyền thực hiện thao tác này. Kiểm tra tài khoản và tenant đang chọn.','Access denied. Check your account and selected tenant.'],
 404:['Không tìm thấy tài nguyên. Làm mới danh sách và kiểm tra lựa chọn.','Resource unavailable. Refresh the list and check your selection.'],
 409:['Trạng thái hiện tại không cho phép thao tác này. Làm mới và kiểm tra tác vụ đang chạy.','The current state prevents this action. Refresh and check pending operations.'],
 413:['Dữ liệu vượt giới hạn. Hãy giảm kích thước tệp.','Request too large. Reduce the file size.'],
 429:['Có quá nhiều yêu cầu. Vui lòng đợi vài phút.','Too many requests. Please wait a few minutes.'],
 network:['Mất kết nối hoặc máy chủ chưa phản hồi. Kiểm tra kết nối và lịch sử tác vụ trước khi gửi lại.','Connection interrupted. Check connectivity and task history before resubmitting.'],
 server:['Máy chủ gặp lỗi. Kiểm tra lịch sử tác vụ trước khi thử lại. Nếu lỗi tiếp diễn, hãy liên hệ quản trị viên.','Server error. Check task history before retrying. Contact your administrator if it persists.'],
 unknown:['Chưa xác nhận được kết quả. Làm mới dữ liệu và kiểm tra lịch sử tác vụ.','Result not confirmed. Refresh and check task history.'],
 website_conflict:['Website hoặc tên miền bị trùng. Kiểm tra danh mục website.','Website conflict. Check existing sites and domains.'],
 reseller_plan_quota_exceeded:['Đại lý đã đạt giới hạn hoặc không có quyền theo gói dịch vụ đại lý. Gán gói lớn hơn cho đại lý hoặc gỡ bớt tài nguyên không dùng.','The reseller has used all websites allowed by its service plan. Assign a larger plan or remove unused websites.'],
 owner_change_disabled:['Tính năng đổi chủ thuê bao đang tắt.','Subscription owner change is switched off.'],
 owner_change_busy:['Thuê bao đang có tác vụ chạy. Đợi hoàn tất rồi thử lại.','The subscription has active work. Wait for it to finish.'],
 owner_change_removing:['Thuê bao đang được gỡ bỏ.','The subscription is being removed.'],
 owner_change_externalLinked:['Thuê bao gắn với hệ thống ngoài; không đổi chủ ở đây.','The subscription is linked to an external system; it cannot be reassigned here.'],
 owner_change_sameOwner:['Khách hàng này đã là chủ sở hữu.','This customer already owns the subscription.'],
 owner_change_legacyLayout:['Thuê bao dùng bố cục lưu trữ cũ; cần di chuyển lưu trữ trước.','The subscription uses the legacy storage layout; migrate storage first.'],
 owner_change_nameConflict:['Khách hàng mới đã có website trùng tên.','The new owner already has a website with the same name.'],
 owner_change_resellerLimit:['Đại lý của khách hàng mới đã đạt giới hạn thuê bao của gói dịch vụ đại lý.','The new owner\'s reseller reached the subscription limit of its reseller plan.'],
 owner_change_serverNotAssigned:['Khách hàng mới chưa được gán máy chủ của thuê bao.','The new owner is not assigned to the subscription\'s server.'],
 website_quota_exceeded:['Đã hết số website được phép. Chọn gói khác hoặc tăng hạn mức.','Website limit reached. Choose another plan or increase its limit.'],
 subscription_server_conflict:['Gói đăng ký thuộc máy chủ khác. Chọn đúng máy chủ của gói.','Select the server assigned to this subscription.'],
 subscription_unavailable:['Gói đăng ký chưa khả dụng. Kiểm tra trạng thái và thời hạn của gói.','Check subscription status and expiry.'],
 idempotency_conflict:['Yêu cầu trước có dữ liệu khác. Kiểm tra lịch sử trước khi tạo yêu cầu mới.','A previous request used different data. Check history first.'],
 restore_confirmation_required:['Cần xác nhận trước khi khôi phục.','Confirm the restore first.'],
 database_credential_key_missing:['Máy chủ chưa cấu hình khóa bảo vệ thông tin cơ sở dữ liệu. Liên hệ quản trị viên.','Ask your administrator to configure the database credential key.'],
 ftp_account_conflict:['Không tạo được tài khoản FTP: tên đã tồn tại, vượt giới hạn gói, hoặc website đang có thao tác khác. Thử lại sau ít phút.','The FTP account could not be saved: the name is taken, the plan limit is reached, or the website has another operation running. Try again in a few minutes.'],
 ftp_account_invalid:['Thông tin tài khoản FTP không hợp lệ. Kiểm tra tên người dùng và thư mục gốc.','Invalid FTP account data. Check the user name and the home directory.'],
 ftp_secret_key_missing:['Quản trị viên cần cấu hình khóa bảo vệ FTP.','Ask your administrator to configure the FTP key.'],
 ftp_port_unavailable:['Máy chủ đã hết cổng FTPS dành cho website mới. Chọn máy chủ khác hoặc liên hệ quản trị viên.','No FTPS port is available on this server. Choose another server or contact an administrator.'],
 server_in_use:['Chỉ xóa được server đang tắt, chưa kết nối Agent và chưa có tài nguyên.','Only a disabled, unenrolled server without resources can be deleted.'],
 database_engine_in_use:['Database server này đã có cơ sở dữ liệu; cần xử lý dữ liệu trước khi xóa cấu hình.','This database server has databases; resolve them before deleting its configuration.'],
 export_root_unavailable:['Thư mục xuất bản sao lưu chưa khả dụng. Kiểm tra cấu hình lưu trữ.','Backup export folder unavailable. Check storage settings.'],
 direct_provisioning_disabled:['Hãy tạo website từ trang Website & Tên miền.','Create a site from Websites & Domains.']
};
export function explain(error,lang,context){
 const raw=String(error?.message??error);
 const status=raw.match(/^(?:Preflight )?HTTP (\d{3})$/)?.[1];
 let key=status||raw;
 if(status==='401'&&context)key=context;
 if(status==='422')key=400;
 if(['408','504'].includes(status)||/failed to fetch|networkerror|load failed/i.test(raw))key='network';
 else if(Number(status)>=500)key='server';
 if(['Confirmation does not match','Chuỗi xác nhận không khớp'].includes(raw))return raw;
 const text=Object.hasOwn(messages,key)?messages[key]:messages.unknown;
 return text[lang==='vi'?0:1]+(status?' (HTTP '+status+')':'');
}
const states={
 queued:'Đang chờ',pending:'Chờ xử lý',leased:'Agent đã nhận',running:'Đang chạy',succeeded:'Hoàn tất',failed:'Thất bại',expired:'Hết hạn',removed:'Đã gỡ',active:'Đang hoạt động',suspended:'Tạm ngưng',ready:'Sẵn sàng',resolved:'Đã xử lý',acknowledged:'Đã xem',open:'Đang mở',disabled:'Đã tắt',sent:'Đã gửi',cancelled:'Đã hủy',needs_review:'Cần kiểm tra',manual_review:'Cần kiểm tra',start:'Khởi động',stop:'Dừng',restart:'Khởi động lại',write:'Ghi tệp',delete:'Xóa',mkdir:'Tạo thư mục',rename:'Đổi tên',list:'Liệt kê',read:'Đọc tệp',upload:'Tải lên',copy:'Sao chép',compress:'Nén ZIP',extract:'Giải nén ZIP'
};
export function stateLabel(value,lang){
 return lang==='vi'&&Object.hasOwn(states,value)?states[value]:value;
}
