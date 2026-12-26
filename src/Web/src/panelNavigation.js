// Pure navigation and metrics rules. No network or write actions.
export function visiblePages(groups, principal, signInOnly) {
  const seen=new Set();
  return groups.flatMap(g=>g.items).filter(p=>p.id==='account'||(principal&&!signInOnly&&(!p.admin||principal.role==='Admin'))).filter(p=>!seen.has(p.id)&&seen.add(p.id));
}
// Groups marked hidden stay routable (navigate, search, titles) but are not drawn in the sidebar.
// Groups marked customerMenu are the Plesk-style customer menu: drawn only for a signed-in non-admin.
export function sidebarGroups(groups, principal) {
  return groups.filter(g=>!g.hidden&&(!g.customerMenu||(!!principal&&principal.role!=='Admin'))&&(!principal||g.items.some(i=>!i.admin||principal.role==='Admin')));
}
// Cheap, admin-only reads for the sidebar count badges of the hosting group.
export function hostingCountRequests() {
  const length=body=>Array.isArray(body)?body.length:NaN;
  const total=body=>body&&Number.isFinite(body.total)?body.total:NaN;
  return [
    {id:'accounts',url:'/api/v1/admin/customers',count:length},
    {id:'resellers',url:'/api/v1/admin/resellers',count:length},
    {id:'domainList',url:'/api/v1/admin/domains?size=1',count:total},
    {id:'subscriptions',url:'/api/v1/admin/subscriptions?size=1',count:total},
    {id:'plans',url:'/api/v1/admin/service-plans',count:length}
  ];
}
export function chooseServer(servers, selected) {
  const enabled=servers.filter(s=>s.enabled===true);
  if(selected==='auto') return selected;
  if(enabled.some(s=>s.serverId===selected)) return selected;
  return enabled.length===1?enabled[0].serverId:'';
}
const tenantPages=new Set(['websites','subscriptions','stats','files','transfer','redirects','ssl','hosting','protected','scheduled','databases','backup','github']);
export function needsTenantList(page, loaded) {
  return tenantPages.has(page)&&!loaded;
}
export function pageReads(page, role, hasTenant, signInOnly) {
  if(!role)return [];
  if(page==='account')return ['sessions'];
  if(signInOnly)return [];
  if(tenantPages.has(page)&&hasTenant)return page==='websites'?['catalog','jobs']:['catalog'];
  if(role==='Admin'&&['accounts','tenants','servers','audit'].includes(page))return [page];
  return [];
}
export function percentUsed(available,total) {
  return Number.isFinite(available)&&Number.isFinite(total)&&total>0&&available>=0&&available<=total?Math.round(100*(1-available/total)):null;
}
export function helpText(page,lang) {
  const tips={
    home:['Xem tình trạng API, máy chủ và gói của khách hàng được chọn. Mở chức năng chi tiết để thao tác.','Review API, server and selected-customer status; open a module to act.'],
    websites:['Chọn khách hàng và gói còn hoạt động; kiểm tra máy chủ, tên miền trước khi xếp hàng. Trạng thái tác vụ không chứng minh website đang chạy.','Select customer and active subscription; verify server and domain before enqueueing. A job state does not prove the site is online.'],
    subscriptions:['Tìm thuê bao và mở Mức sử dụng để xem dung lượng, lưu lượng và hạn mức.','Find a subscription and open Usage to review storage, traffic and limits.'],
    backup:['Chọn website; tải danh sách backup và kiểm tra checksum, thời hạn trước khi phục hồi.','Select a website; review backups, checksums and retention before restoring.'],
    databases:['Chọn website; xem engine được bật trên máy chủ và danh sách database.','Choose a website; inspect enabled engines and databases.'],
    files:['Chọn website; chỉ sử dụng đường dẫn tương đối trong Document Root.','Choose a website; use relative paths inside Document Root only.'],
    transfer:['Chọn website và xem FTPS/SFTP; không chia sẻ mật khẩu hoặc khóa riêng.','Choose a website and review FTPS/SFTP; never share passwords or private keys.'],
    ssl:['Chọn website; xem chứng chỉ, bật/tắt SSL tự động, tải chứng chỉ riêng và kiểm tra DNS. Trạng thái xếp hàng chưa có nghĩa là đã có HTTPS.','Pick a website; review certificates, toggle automatic SSL, upload your own and check DNS. Queued does not mean HTTPS is active.'],
    hosting:['Chọn website đã tạo xong; Document Root, runtime PHP/ASP.NET và giới hạn CPU/RAM. Website phải được Stop trước khi Agent áp dụng.','Pick a finished website; Document Root, PHP/ASP.NET runtime and CPU/RAM limits. The website must be stopped before the Agent applies changes.'],
    redirects:['Chọn website; kiểm tra chuyển hướng trước khi lưu.','Choose a site; verify redirects before saving.'],
    scheduled:['Chọn website; thêm tác vụ, chọn lịch (giờ máy chủ) hoặc nhập cron.','Choose a site; add a task and pick a schedule (server clock) or enter cron.'],
    github:['Chọn website; kiểm tra kho và nhánh trước khi triển khai.','Choose a site; check repository and branch before deployment.'],
    processes:['Chọn máy chủ rồi tìm theo tên hoặc PID. CPU là tổng số giây đã dùng.','Select a server and search by name or PID. CPU is cumulative seconds.'],
    alerts:['Lọc theo máy chủ và trạng thái. Đánh dấu đã xem không đóng sự cố.','Filter by server and state. Acknowledging an alert does not resolve it.'],
    monitoring:['Xem telemetry có thời điểm nhận; dữ liệu cũ không chứng minh máy chủ khỏe.','Review telemetry timestamps; stale data does not establish server health.'],
    serverOverview:['Xem CPU, RAM, ổ đĩa, thời gian hoạt động và dịch vụ chính của từng máy chủ; dữ liệu cũ được đánh dấu và không chứng minh máy chủ khỏe.','Review CPU, RAM, disks, uptime and key services per server; stale data is flagged and does not establish health.'],
    serverServices:['Trạng thái dịch vụ lấy từ Agent. Điều khiển mặc định tắt; khi bật chỉ dùng được cho danh sách cố định và phải gõ lại tên dịch vụ.','Service states come from the Agent. Control is off by default; when on it only covers a fixed list and requires typing the service name.'],
    serverTasks:['Xem kho sao lưu của máy chủ và cảnh báo sao lưu/SSL đang mở; mở Sao lưu & Phục hồi để thao tác.','Review server backup storage and open backup/SSL alerts; open Backup & Restore to act.'],
    serverLogs:['Xem nhật ký hoạt động gần nhất theo nhóm và kết quả. Nội dung yêu cầu và mật khẩu không được lưu ở đây.','Review recent audit events by group and outcome. Request bodies and secrets are never stored here.'],
    serverNotify:['Xem trạng thái trung tâm cảnh báo và email cảnh báo. Cấu hình đặt trên máy chủ panel, không hiển thị mật khẩu.','Review alert center and alert email status. Configuration lives on the panel server; passwords are never shown.'],
    servers:['Kiểm tra đăng ký, kết nối Agent và quyền gán khách hàng trước thay đổi.','Check enrollment, Agent connection and customer assignments before changes.'],
    accounts:['Xem danh sách tài khoản và vai trò; thay đổi quyền có thể thu hồi phiên.','Review accounts and roles; permission changes may revoke sessions.'],
    tenants:['Chọn khách hàng để xem và quản lý thành viên.','Select a customer to inspect and manage membership.'],
    audit:['Dùng lọc hành động/kết quả để kiểm tra nhật ký, sau đó làm mới.','Filter action/outcome to inspect audit records; refresh after changes.'],
    sslOverview:['Xem chứng chỉ của mọi website: ngày hết hạn, tự gia hạn, lỗi phát hành. Chỉ đọc.','Review every website certificate: expiry, auto-renew, issue errors. Read only.'],
    pleskImport:['Nhập khách hàng, đại lý, gói và thuê bao từ Plesk (chỉ đọc). Luôn Xem trước trước khi nhập; có thể Rollback.','Import customers, resellers, plans and subscriptions from Plesk (read only). Always preview first; a run can be rolled back.'],
    migrations:['Kiểm tra backup nguồn, tài nguyên đích và staging; không chuyển DNS trước kiểm chứng.','Verify source backup, destination capacity and staging before DNS cutover.'],
    recovery:['Kiểm tra tác vụ cần xử lý trước khi cách ly; không tự chạy lại.','Review affected jobs before quarantine; do not replay automatically.'],
    plans:['Đối chiếu quota và quyền gói trước khi lưu hoặc thay đổi giá.','Review quotas and plan permissions before saving.'],
    tools:['Chỉ tạo API key theo quyền tối thiểu; không dùng key quản trị trong AI chat.','Create least-privilege API keys; never paste administrative keys into AI chat.'],
    stats:['Xem mức dùng đĩa, lưu lượng và số lượng tài nguyên của gói; tab Nhật ký cho đọc log truy cập IIS của từng website (chỉ đọc).','Review disk, traffic and resource counts of the plan; the Logs tab reads the IIS access logs of each website (read-only).'],
    account:['Quản lý phiên và bảo mật tài khoản; lưu mã khôi phục an toàn.','Manage sessions and account security; store recovery codes securely.']
  };
  return (tips[page]||tips.home)[lang==='vi'?0:1];
}
