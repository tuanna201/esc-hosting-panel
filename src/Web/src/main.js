import ServicePlans from './ServicePlans.js';
import PasswordReset from './PasswordReset.js';
import ForgotPassword from './ForgotPassword.js';
import ResetByEmail from './ResetByEmail.js';
import ForcePasswordChange from './ForcePasswordChange.js';
import TempPasswordDialog from './TempPasswordDialog.js';
import EmailSettings from './EmailSettings.js';
import {usageAmount} from './usageAmount.js';
import {explain,stateLabel} from './feedback.js';
import SiteCards from './SiteCards.js';
import UsagePanel from './UsagePanel.js';
import {ChartColumn,House,ListTree,Bell,Monitor,Layers,BookOpen,Folder,Cable,CornerUpRight,Clock,Database,Github,Users,Building,Server,Activity,ArrowRightLeft,Archive,History,ScrollText,Settings,User,Search,ChevronDown,ShieldCheck} from 'lucide-vue-next';
const icons={home:House,processes:ListTree,alerts:Bell,websites:Monitor,domainList:Monitor,subscriptions:Layers,plans:BookOpen,files:Folder,transfer:Cable,redirects:CornerUpRight,protected:ShieldCheck,scheduled:Clock,databases:Database,stats:ChartColumn,github:Github,accounts:Users,resellers:Users,tenants:Building,servers:Server,serverOverview:Server,monitoring:Activity,migrations:ArrowRightLeft,pleskImport:ArrowRightLeft,sslOverview:ShieldCheck,backup:Archive,recovery:History,audit:ScrollText,tools:Settings,account:User};
import { computed, createApp, ref, watch } from 'vue';
import './style.css';
import './subscriptions.css';
import './resellers.css';
import './loginAs.css';
import { LoginAsBanner, LoginAsDialog, createLoginAs } from './loginAs.js';
import './file-manager.css';
import FileManager from './FileManager.js';
import FleetPanel from './FleetPanel.js';
import WebsiteFirewallPanel from './WebsiteFirewallPanel.js';
import DashboardPanel from './DashboardPanel.js';
import CustomerOnboarding from './CustomerOnboarding.js';
import CustomerWorkspace from './CustomerWorkspace.js';
import AdminDomainList from './AdminDomainList.js';
import SubscriptionsPage from './SubscriptionsPage.js';
import FtpAccountsPage,{disablePayload} from './ftpAccounts.js';
import DatabasesPage from './DatabasesPage.js';
import TenantPicker,{autoTenant} from './TenantPicker.js';
import { activeFilterCount, emptyCustomerFilters, filterCustomers } from './customerFilters.js';
import { planCustomerStatus, applyCustomerStatus, customerRemoveSupported, customerMoveSupported, customerConvertSupported, customerImpersonateSupported, customerProvider, moveRequest, convertRequest, ownershipError } from './customerActions.js';
import { chooseServer, pageReads, visiblePages, helpText, needsTenantList, sidebarGroups, hostingCountRequests } from './panelNavigation.js';
import { saveSession, clearSession as forgetSession, restoreSession } from './sessionStore.js';
import { ACTIVITY_THROTTLE_MS, createSessionWatcher, isSessionFailure, parseSession, remainingSeconds, shouldAutoExtend } from './sessionExpiry.js';
import ResellersPage from './ResellersPage.js';
import SslOverviewPage from './SslOverviewPage.js';
import SslNotices from './SslNotices.js';
import SslUploadForm from './SslUploadForm.js';
import DnsHints from './DnsHints.js';
import { expiryWarning, expiryWarningText } from './sslExpiry.js';
import { planExpiryWarnings, planExpiryText } from './planExpiry.js';
import PlanExpiryNotices from './PlanExpiryNotices.js';
import SubUsers from './SubUsers.js';
import ProtectedDirs from './ProtectedDirs.js';
import PleskImportPage from './PleskImportPage.js';
import BackupAdmin from './BackupAdmin.js';
import { canDelete, canRestore, isExpiring, originLabel, formatBytes, outcomeLabel } from './backupHelpers.js';
import StatsLogsPage from './StatsLogsPage.js';
import AccountUsage from './AccountUsage.js';
import ToolsHub from './ToolsHub.js';
import ServerManagement from './ServerManagement.js';
import { SERVER_VIEWS } from './serverManagementHelpers.js';

const messages = {
  vi: { subtitle:'Bản thử nghiệm · Chỉ chạy cục bộ', health:'Trạng thái API', key:'Khóa thử nghiệm', metrics:'Tài nguyên máy API', load:'Đọc CPU, RAM, ổ đĩa và dịch vụ', memory:'RAM khả dụng / tổng', disk:'Ổ đĩa khả dụng / tổng', login:'Đăng nhập thử nghiệm', username:'Tên đăng nhập', password:'Mật khẩu', signin:'Đăng nhập', signout:'Đăng xuất', session:'Phiên hiện tại', jobs:'Công việc website', tenant:'Khách hàng', server:'Máy chủ', platform:'Nền tảng', name:'Tên website', host:'Tên miền', port:'Cổng', check:'Kiểm tra dữ liệu', enqueue:'Đưa vào hàng đợi', refresh:'Đọc danh sách', warning:'Công việc đang chờ không có nghĩa website đã được tạo. Agent chưa thực thi IIS.', failure:'Không thực hiện được yêu cầu', noJobs:'Chưa có công việc.',agentMetrics:'Tài nguyên agent',loadAgent:'Đọc tài nguyên agent',received:'Nhận lúc',expired:'Lease hết hạn — cần kiểm tra' },
  en: { subtitle:'Alpha · Local use only', health:'API status', key:'Development key', metrics:'API host resources', load:'Read CPU, RAM, disks and services', memory:'Available / total RAM', disk:'Available / total disk', login:'Experimental sign in', username:'Username', password:'Password', signin:'Sign in', signout:'Sign out', session:'Current session', jobs:'Website jobs', tenant:'Customer', server:'Server', platform:'Platform', name:'Site name', host:'Hostname', port:'Port', check:'Validate input', enqueue:'Queue job', refresh:'Load jobs', warning:'A queued job does not mean a website was created. IIS execution is not enabled.', failure:'Request failed', noJobs:'No jobs yet.',agentMetrics:'Agent resources',loadAgent:'Read agent resources',received:'Received at',expired:'Lease expired — review required' }
};
createApp({
 components: { ProtectedDirs, BackupAdmin, ServicePlans, PasswordReset, SiteCards, UsagePanel, FleetPanel, WebsiteFirewallPanel, DashboardPanel, CustomerOnboarding, CustomerWorkspace, AdminDomainList, SubscriptionsPage, ResellersPage, PleskImportPage, SslOverviewPage, SslNotices, PlanExpiryNotices, SubUsers, SslUploadForm, DnsHints, LoginAsBanner, LoginAsDialog, FileManager, TenantPicker, FtpAccountsPage, DatabasesPage, StatsLogsPage, AccountUsage, ToolsHub, ServerManagement, ForgotPassword, ResetByEmail, ForcePasswordChange, TempPasswordDialog, EmailSettings },
 setup() {
  const deviceTrustDays=ref(0),remember=ref(false),rememberedUntil=ref(null);
  // Session expiry: the server slides an idle window; the app extends it while the user is active, warns shortly
  // before it ends and signs out (with a visible message) when it does. A remembered device renews it silently.
  const sessionNotice=ref(''), sessionWarning=ref(false), sessionSeconds=ref(0), sessionExtending=ref(false), sessionCanExtend=ref(true), sessionExpiresAt=ref(0), sessionMaxAt=ref(0), trustedDevices=ref([]);
  const DEVICE_HINT='esc.device';
  function loadStoredToken(){ try{ return !!globalThis.sessionStorage?.getItem('esc.session'); }catch{ return false; } }
  const restoring=ref(loadStoredToken());
  const deviceHint=()=>{try{return globalThis.localStorage?.getItem(DEVICE_HINT)==='1';}catch{return false;}};
  const setDeviceHint=on=>{try{on?globalThis.localStorage?.setItem(DEVICE_HINT,'1'):globalThis.localStorage?.removeItem(DEVICE_HINT);}catch{}};
  let idleMs=30*60000, lastActivity=0, lastExtend=0, countdown=null, sessionExpiring=false, lastProbe=0;
  const lang=ref('vi'), status=ref('…'), devKey=ref(''), metrics=ref(null), services=ref([]), metricsError=ref('');
  const resetting=ref(false), resetDone=ref(false), recoveryReset=ref(false), mustChange=ref(false), tempTarget=ref(null);
  // Link from the reset e-mail: https://panel.esc.vn/#reset=TOKEN. The fragment is removed from the address bar at once.
  const resetToken=ref((()=>{try{const m=/^#reset=([A-Za-z0-9_-]{43})$/.exec(globalThis.location?.hash||'');if(m){globalThis.history?.replaceState(null,'',globalThis.location.pathname+globalThis.location.search);return m[1];}}catch{}return '';})());
  function finishEmailReset(){resetToken.value='';resetDone.value=true;resetting.value=false;}
  const username=ref(''), password=ref(''), token=ref(''), principal=ref(null), authError=ref(''), signingIn=ref(false), activeSessions=ref([]), totpCode=ref(''), mfaPassword=ref(''), mfaCode=ref(''), mfaSecret=ref(''), mfaBusy=ref(false), mfaNotice=ref(''), recoveryCode=ref(''), recoveryMode=ref(false), recoveryCodes=ref([]);
  const signInOnly = ref(false), mfaRequired=ref(false), mfaDisabled=ref(false), useMfa=ref(false), navSearch=ref('');
  const websiteFirewallEnabled = ref(false), firewallServer = ref('');
  watch(token, () => { firewallServer.value = ''; });
  const websiteCatalog=ref(null), websiteServers=ref([]), websiteBusy=ref(false), websiteError=ref('');
  const databaseSite=ref(''), databaseList=ref([]), databaseEngines=ref([]), databaseBusy=ref(false), databaseError=ref(''), databaseEngine=ref('sqlserver'), databaseQuotaMb=ref(256), databaseCredential=ref('');
  const backupManage=ref(false), backupSubscription=ref(''), backupSubResult=ref([]), backupDeleteConfirm=ref(false), backupSite=ref(''), backupList=ref([]), backupItems=ref([]), backupBusy=ref(false), backupError=ref(''), backupScope=ref('full'), backupRetentionDays=ref(7), backupSelected=ref(''), restoreConfirm=ref(false), backupExports=ref([]);
  const backupScheduleEnabled=ref(false), backupScheduleScope=ref('full'), backupCadence=ref('daily'), backupDayOfWeek=ref(1), backupTimeUtc=ref('02:00'), backupScheduleRetention=ref(7), backupNextRunUtc=ref(null);
  const backupStorageServer=ref(''), backupStorageBusy=ref(false), backupStorageError=ref(''), backupStorageProvider=ref('local'), backupStorageEndpoint=ref(''), backupStorageRegion=ref(''), backupStorageBucket=ref(''), backupStoragePrefix=ref('esc-hosting'), backupStorageEnabled=ref(true);
  const databaseServer=ref(''), serverDatabaseEngines=ref([]), databaseAdminBusy=ref(false), databaseAdminError=ref(''), newDatabaseEngine=ref('sqlserver'), newDatabaseVersion=ref('');
  const memberMappings=ref([]), memberMappingBusy=ref(false), memberMappingError=ref(''), memberProductId=ref(''), memberPlanId=ref(''), memberMappingEnabled=ref(true);
  const servicePlans=ref([]), planBusy=ref(false), planError=ref('');
  const subscriptions=ref([]), selectedSubscription=ref('');
  const partnerClients=ref([]), partnerBusy=ref(false), partnerError=ref(''), partnerTenant=ref(''), partnerName=ref(''), partnerRead=ref(true), partnerWrite=ref(false), partnerSecret=ref('');
  const migrations=ref([]), migrationBusy=ref(false), migrationError=ref(''), migrationSourceTenant=ref(''), migrationSourceSite=ref(''), migrationSourceBackup=ref(''), migrationSourceWebsites=ref([]), migrationSourceBackups=ref([]), migrationTargetTenant=ref(''), migrationTargetSubscription=ref(''), migrationTargetServer=ref(''), migrationTargetSubscriptions=ref([]), migrationTargetServers=ref([]), migrationSiteName=ref(''), migrationHostname=ref(''), migrationPort=ref(80);
  const githubSite=ref(''), githubView=ref(null), githubBusy=ref(false), githubError=ref(''), githubOwner=ref(''), githubRepo=ref(''), githubBranch=ref('main'), githubEnabled=ref(true), githubRotateTrigger=ref(false), githubTriggerToken=ref(''), githubCommit=ref('');
  const serviceSite=ref(''), fileOps=ref([]), fileBusy=ref(false), fileError=ref(''), fileResultText=ref('');
  const transferAccess=ref([]), transferBusy=ref(false), transferError=ref(''), transferProtocol=ref('sftp'), transferLogin=ref(''), transferKey=ref(''), transferPort=ref(21000), transferEnabled=ref(false), transferCredential=ref(''), ftpNotice=ref('');
  const httpRules=ref([]), ruleBusy=ref(false), ruleError=ref(''), ruleKind=ref('redirect'), ruleSource=ref('/'), ruleTarget=ref(''), ruleStatus=ref(301);
  const scheduledTasks=ref([]), taskBusy=ref(false), taskError=ref(''), taskName=ref(''), taskActionKind=ref('httpGet'), taskActionValue=ref('/'), taskScheduleKind=ref('daily'), taskScheduleValue=ref('00:00'), taskEnabled=ref(false);
  function resetBackups(){backupSubscription.value='';backupSubResult.value=[];backupDeleteConfirm.value=false;backupSite.value='';backupList.value=[];backupItems.value=[];backupExports.value=[];backupBusy.value=false;backupError.value='';backupSelected.value='';restoreConfirm.value=false;backupNextRunUtc.value=null;}
  function resetDatabases(){databaseSite.value='';databaseList.value=[];databaseEngines.value=[];databaseBusy.value=false;databaseError.value='';databaseCredential.value='';}
  function resetSiteServices(){serviceSite.value='';fileOps.value=[];fileBusy.value=false;fileError.value='';fileResultText.value='';transferAccess.value=[];transferBusy.value=false;transferError.value='';transferPort.value=21000;transferCredential.value='';httpRules.value=[];ruleBusy.value=false;ruleError.value='';scheduledTasks.value=[];taskBusy.value=false;taskError.value='';}
  let websiteGeneration=0, domainGeneration=0, operationGeneration=0;
  const operationSite=ref(''), operations=ref(null), operationBusy=ref(false), operationError=ref('');
  const retentionSite=ref(''), retentionView=ref(null), retentionPreflight=ref(null), retentionBusy=ref(false), retentionError=ref('');
  const settingsSite=ref(''), settingsBusy=ref(false), settingsError=ref(''), documentRoot=ref('.'), runtimeKind=ref('static'), runtimeVersion=ref(''), runtimeOptions=ref([]), cpuLimitPercent=ref(0), privateMemoryMb=ref(0);
  const httpsRedirect=ref(null), httpsRedirectBusy=ref(false), httpsRedirectError=ref('');
  const sslSite=ref(''), sslView=ref(null), sslBusy=ref(false), sslError=ref('');
  const runtimeServer=ref(''), serverRuntimes=ref([]), runtimeBusy=ref(false), runtimeError=ref(''), newRuntimeKind=ref('php'), newRuntimeVersion=ref('');
  function resetSettings(){settingsSite.value='';settingsBusy.value=false;settingsError.value='';documentRoot.value='.';runtimeKind.value='static';runtimeVersion.value='';runtimeOptions.value=[];cpuLimitPercent.value=0;privateMemoryMb.value=0;}
  function resetOperations(){operationGeneration++;operationSite.value='';operations.value=null;operationBusy.value=false;operationError.value='';}
  const domainSite=ref(''), domains=ref(null), domainHost=ref(''), domainKind=ref('subdomain'), domainBusy=ref(false), domainError=ref('');
  function resetDomains() {domainGeneration++;domainSite.value='';domains.value=null;domainHost.value='';domainKind.value='subdomain';domainBusy.value=false;domainError.value='';}
  const tenant=ref(''), server=ref(''), platform=ref('windows'), name=ref(''), hostname=ref(''), port=ref(80), jobs=ref(null), result=ref(''), serverMetrics=ref(null);
  const adminAccounts=ref([]), adminBusy=ref(false), adminError=ref(''), newUsername=ref(''), newPassword=ref(''), newRole=ref('Customer'), selectedRoles=ref({});
  const customers=ref([]), customerBusy=ref(false), customerError=ref(''), customerSearch=ref(''), customerFormOpen=ref(false), activeCustomer=ref(null);
  const customerDomainDraft=ref(null);
  const custSel=ref([]), custPageSize=ref(10), custPageNo=ref(1), custStatusBusy=ref(false);
  const custAdv=ref(emptyCustomerFilters()), custAdvCount=computed(()=>activeFilterCount(custAdv.value));
  const filteredCustomers=computed(()=>{const q=customerSearch.value.trim().toLocaleLowerCase();return filterCustomers(customers.value,custAdv.value).filter(c=>!q||[c.customerName,c.username,c.tenantId,c.subscriptionNames,c.hostnames,c.serverIds].some(v=>String(v||'').toLocaleLowerCase().includes(q)));});
  const custPages=computed(()=>custPageSize.value===0?1:Math.max(1,Math.ceil(filteredCustomers.value.length/custPageSize.value)));
  const pagedCustomers=computed(()=>custPageSize.value===0?filteredCustomers.value:filteredCustomers.value.slice((custPageNo.value-1)*custPageSize.value,custPageNo.value*custPageSize.value));
  watch([customerSearch,custPageSize,custAdv],()=>{custPageNo.value=1;custSel.value=[];},{deep:true});
  const custAllSelected=computed(()=>pagedCustomers.value.length>0&&pagedCustomers.value.every(c=>custSel.value.includes(c.accountId)));
  function toggleAllCustomers(e){custSel.value=e.target.checked?pagedCustomers.value.map(c=>c.accountId):[];}
  const custSelectedRows=computed(()=>customers.value.filter(c=>custSel.value.includes(c.accountId)));
  const custStatusMenu=ref(false), custStatusDialog=ref(null), custStatusResults=ref([]);
  const custRemoveOpen=ref(false), custRemoveConfirm=ref(false);
  const custConvertOpen=ref(false), custConvertPlans=ref({});
  function openCustomerConvert(){
   if(!custSel.value.length||custStatusBusy.value||principal.value?.role!=='Admin')return;
   custConvertError.value='';custConvertPlans.value=Object.fromEntries(custSel.value.map(id=>[id,'custom']));
   custConvertOpen.value=true;
  }
  function closeCustomerConvert(){if(custOwnBusy.value)return;custConvertOpen.value=false;custConvertPlans.value={};custConvertError.value='';}
  const custMoveOpen=ref(false), custMoveOwner=ref('admin'), custMoveOwners=ref([]), custMoveError=ref('');
  async function openCustomerMove(){
   if(!custSel.value.length||custStatusBusy.value||principal.value?.role!=='Admin')return;
   custMoveOwner.value='admin';custMoveOwners.value=[];custMoveError.value='';custMoveOpen.value=true;
   const generation=authGeneration,requestedToken=token.value;
   try{
    const r=await fetch('/api/v1/admin/resellers',{headers:{Authorization:'Bearer '+requestedToken},cache:'no-store'});
    if(!r.ok)throw Error('HTTP '+r.status);
    const data=await r.json();
    if(generation===authGeneration&&requestedToken===token.value)custMoveOwners.value=data;
   }catch(e){if(generation===authGeneration)custMoveError.value=explain(e,lang.value);}
  }
  function closeCustomerMove(){if(custOwnBusy.value)return;custMoveOpen.value=false;custMoveError.value='';}
  const custOwnBusy=ref(false), custConvertError=ref('');
  async function applyOwnership(req,fail,done){
   if(custOwnBusy.value||principal.value?.role!=='Admin')return;
   const generation=authGeneration,requestedToken=token.value;
   custOwnBusy.value=true;fail('');
   try{
    const r=await fetch(req.url,{method:'POST',headers:{Authorization:'Bearer '+requestedToken,'Content-Type':'application/json'},body:JSON.stringify(req.body),cache:'no-store'});
    if(generation!==authGeneration||requestedToken!==token.value)return;
    if(!r.ok){fail(ownershipError(r.status,lang.value==='vi'));return;}
    custSel.value=[];done();loadCustomers();
   }catch(e){if(generation===authGeneration)fail(explain(e,lang.value));}
   finally{if(generation===authGeneration)custOwnBusy.value=false;}
  }
  function confirmCustomerMove(){
   if(!customerMoveSupported||!custMoveOwner.value)return;
   return applyOwnership(moveRequest(custSelectedRows.value,custMoveOwner.value),m=>{custMoveError.value=m;},()=>{custMoveOpen.value=false;});
  }
  function confirmCustomerConvert(){
   if(!customerConvertSupported)return;
   return applyOwnership(convertRequest(custSelectedRows.value),m=>{custConvertError.value=m;},()=>{custConvertOpen.value=false;custConvertPlans.value={};});
  }
  function custLabel(c){return c.customerName||c.username;}
  function chooseCustomerStatus(next){
   custStatusMenu.value=false;
   if(!custSel.value.length||custStatusBusy.value||principal.value?.role!=='Admin')return;
   custStatusResults.value=[];
   custStatusDialog.value=planCustomerStatus(custSelectedRows.value,next);
  }
  function closeCustomerStatusDialog(){if(custStatusBusy.value)return;custStatusDialog.value=null;custStatusResults.value=[];}
  async function confirmCustomerStatus(){
   const plan=custStatusDialog.value;
   if(!plan||custStatusBusy.value||custStatusResults.value.length||principal.value?.role!=='Admin')return;
   const generation=authGeneration,requestedToken=token.value;
   custStatusBusy.value=true;customerError.value='';
   const results=await applyCustomerStatus(plan,async(id,enabled)=>{
    const r=await fetch('/api/v1/admin/accounts/'+encodeURIComponent(id)+'/enabled',{method:'PUT',headers:{Authorization:'Bearer '+requestedToken,'Content-Type':'application/json'},body:JSON.stringify({enabled}),cache:'no-store'});
    if(!r.ok)throw Error('HTTP '+r.status);
   });
   if(generation!==authGeneration||requestedToken!==token.value)return;
   custStatusResults.value=results;
   custSel.value=results.filter(r=>!r.ok).map(r=>r.accountId);
   custStatusBusy.value=false;
   loadCustomers();
  }
  function openCustomerRemove(){if(!custSel.value.length||principal.value?.role!=='Admin')return;custRemoveConfirm.value=false;custRemoveOpen.value=true;}
  function closeCustomerRemove(){custRemoveOpen.value=false;custRemoveConfirm.value=false;}
  const custCanRemove=computed(()=>customerRemoveSupported&&custRemoveConfirm.value);
  const roles=['Admin','Reseller','Customer'];
  const agentStatusLabels={vi:{online:'Trực tuyến',offline:'Mất kết nối',neverSeen:'Chưa kết nối',unenrolled:'Chưa đăng ký',disabled:'Vô hiệu hóa'},en:{online:'Online',offline:'Offline',neverSeen:'Never seen',unenrolled:'Unenrolled',disabled:'Disabled'}};
  const page=ref('account'), menuOpen=ref(false);
  const loginAs=createLoginAs({token,principal,tenant,page,signInOnly,sessionNotice,navigate:id=>navigate(id),beginSessionWatch:b=>beginSessionWatch(b),extendSession:()=>extendSession()});
  const {target:loginAsTarget,impersonation,open:openLoginAs,cancel:cancelLoginAs,started:startLoginAs,exit:exitLoginAs}=loginAs;
  const receipt=ref('');
  let noticeId=0;
  watch([page,token,tenant,lang],()=>{receipt.value='';noticeId++;},{flush:'sync'});
  async function fetch(url,options={}){
   const response=await request(url,options);
   if(isSessionFailure(url,response.status,options.headers?.Authorization,token.value)) endSession('expired');
   else if(response.status===403&&token.value&&!String(url).startsWith('/api/v1/auth/')) probeSession();
   return response;
  }
  async function request(url,options={}){
   if(!options.method||options.method==='GET'||url.startsWith('/api/v1/auth/')||url.includes('/validate/')||url.endsWith('/files'))return globalThis.fetch(url,options);
   const id=++noticeId;
   receipt.value='';
   const response=await globalThis.fetch(url,options);
   if(response.ok&&noticeId===id){
    receipt.value=response.status===202
     ?(lang.value==='vi'?'Đã nhận yêu cầu. Kiểm tra lịch sử tác vụ để biết kết quả.':'Request accepted. Check task history for the result.')
     :(lang.value==='vi'?'Máy chủ đã nhận và phản hồi yêu cầu thành công.':'The server accepted your request.');
    setTimeout(()=>{if(id===noticeId)receipt.value='';},6500);
   }
   return response;
  }
  const auditEvents=ref(null), auditAction=ref(''), auditOutcome=ref(''), auditBusy=ref(false), auditError=ref('');
  const recoveryBusy=ref(false), recoveryResult=ref(null), recoveryError=ref('');
  const version=ref(''), folded=ref({});
  const navGroups=[
   {vi:'Tổng quan',en:'Overview',items:[{id:'home',vi:'Trang chủ',en:'Home',icon:'⌂'}]},
   {vi:'Cài đặt',en:'Settings',items:[{id:'emailSettings',vi:'Cài đặt email (SMTP)',en:'Email (SMTP) settings',icon:'✉',admin:true}]},
   {vi:'Dịch vụ lưu trữ',en:'Hosting services',items:[{id:'accounts',vi:'Khách hàng',en:'Customers',icon:'♙',admin:true},{id:'resellers',vi:'Đại lý',en:'Resellers',admin:true},{id:'domainList',vi:'Tên miền',en:'Domains',admin:true},{id:'subscriptions',vi:'Thuê bao',en:'Subscriptions',icon:'▤'},{id:'plans',vi:'Gói dịch vụ',en:'Service Plans',icon:'▧',admin:true}]},
   // Plesk-style customer menu: shown only to customers/resellers. Admins reach these pages from a subscription's detail page.
   {customerMenu:true,vi:'Dịch vụ của tôi',en:'My services',items:[{id:'websites',vi:'Website & Tên miền',en:'Websites & Domains',icon:'◎'},{id:'files',vi:'Tệp',en:'Files',icon:'▱'},{id:'databases',vi:'Cơ sở dữ liệu',en:'Databases',icon:'▥'},{id:'transfer',vi:'FTP / SFTP',en:'FTP / SFTP',icon:'⇄'},{id:'backup',vi:'Sao lưu',en:'Backup',icon:'↻'},{id:'scheduled',vi:'Tác vụ định kỳ',en:'Scheduled Tasks',icon:'◷'},{id:'stats',vi:'Thống kê & Nhật ký',en:'Statistics & Logs',icon:'▤'}]},
   // Routable but not shown in the sidebar: reached from a website's tools.
   {hidden:true,vi:'Công cụ thuê bao',en:'Subscription tools',items:[{id:'redirects',vi:'Redirect & Error Pages',en:'Redirects & Error Pages',icon:'↪'},{id:'protected',vi:'Thư mục có mật khẩu',en:'Password-protected directories',icon:'🔒'},{id:'github',vi:'GitHub Deployment',en:'GitHub Deployment',icon:'⌘'}]},
   // Routable but not shown in the sidebar: reached from a customer's "Access" action. Customers are managed on the Customers page.
   {hidden:true,vi:'Quyền truy cập khách hàng',en:'Customer access',items:[{id:'tenants',vi:'Quyền truy cập khách hàng',en:'Customer access',icon:'▦',admin:true}]},
   {vi:'Quản trị máy chủ',en:'Server management',items:[{id:'serverOverview',vi:'Quản lý máy chủ',en:'Server Management',icon:'▣',admin:true},{id:'servers',vi:'Máy chủ Windows',en:'Windows Servers',icon:'▣',admin:true},{id:'processes',vi:'Danh sách tiến trình',en:'Process List',admin:true},{id:'alerts',vi:'Trung tâm cảnh báo',en:'Alert Center',admin:true},{id:'monitoring',vi:'Giám sát',en:'Monitoring',icon:'◴',admin:true},{id:'sslOverview',vi:'Chứng chỉ SSL',en:'SSL certificates',icon:'🔒',admin:true},{id:'migrations',vi:'Migration Hosting',en:'Hosting Migration',icon:'⇢',admin:true},{id:'pleskImport',vi:'Nhập từ Plesk',en:'Import from Plesk',icon:'⇥',admin:true},{id:'backup',vi:'Sao lưu & Phục hồi',en:'Backup & Restore',icon:'↻',admin:true},{id:'recovery',vi:'Khôi phục tác vụ',en:'Job Recovery',icon:'↻',admin:true},{id:'audit',vi:'Nhật ký hoạt động',en:'Audit Log',icon:'▤',admin:true},{id:'tools',vi:'Công cụ & Cài đặt',en:'Tools & Settings',icon:'⚙',admin:true}]},
   {hidden:true,vi:'Quản lý máy chủ',en:'Server management',items:[{id:'serverServices',vi:'Dịch vụ máy chủ',en:'Server services',admin:true},{id:'serverTasks',vi:'Tác vụ & sao lưu máy chủ',en:'Server tasks & backup',admin:true},{id:'serverLogs',vi:'Nhật ký máy chủ',en:'Server logs',admin:true},{id:'serverNotify',vi:'Thông báo máy chủ',en:'Server notifications',admin:true}]},
   {vi:'Cá nhân',en:'Personal',items:[{id:'account',vi:'Tài khoản của tôi',en:'My Account',icon:'♙'}]}
  ];
  const navCounts=ref({});
  async function loadNavCounts(){
   if(principal.value?.role!=='Admin'||signInOnly.value)return;
   const generation=authGeneration,requestedToken=token.value,next={};
   await Promise.all(hostingCountRequests().map(async({id,url,count})=>{
    try{
     const r=await fetch(url,{headers:{Authorization:'Bearer '+requestedToken},cache:'no-store'});
     if(r.ok){const n=count(await r.json());if(Number.isFinite(n))next[id]=n;}
    }catch{/* badge is optional */}
   }));
   if(generation===authGeneration&&requestedToken===token.value)navCounts.value=next;
  }
  const hostingNavIds=['accounts','resellers','domainList','subscriptions','plans'];
  watch(page,id=>{if(hostingNavIds.includes(id))loadNavCounts();});
  watch(token,t=>{if(t&&!mustChange.value)loadNavCounts();else navCounts.value={};});
  function navigate(id) { if(mustChange.value&&id!=='account') return; if(!visiblePages(navGroups,principal.value,signInOnly.value).some(i=>i.id===id)) return; page.value=id; menuOpen.value=false; navSearch.value=''; }
  function navigationMatches(){return visiblePages(navGroups,principal.value,signInOnly.value).filter(i=>i[lang.value].toLocaleLowerCase().includes(navSearch.value.trim().toLocaleLowerCase()));}
  const adminServers=ref([]), assignedServers=ref([]), serverBusy=ref(false), serverError=ref(''), newServerId=ref(''), serverTenant=ref(''), selectedServer=ref(''), certificateServer=ref(''), certificateBase64=ref('');
  async function serverRequest(action, id=null) {
   if(serverBusy.value || principal.value?.role!=='Admin') return;
   const generation=authGeneration, requestedToken=token.value, target=serverTenant.value;
   const current=()=>generation===authGeneration && requestedToken===token.value;
   const headers={Authorization:'Bearer '+requestedToken,'Content-Type':'application/json'};
   const base='/api/v1/admin/servers', tenantBase='/api/v1/admin/tenants/'+encodeURIComponent(target)+'/servers';
   serverBusy.value=true; serverError.value='';
   try {
    if(action==='register') {
     const r=await fetch(base,{method:'POST',headers,body:JSON.stringify({serverId:newServerId.value}),cache:'no-store'});
     if(!r.ok) throw Error('HTTP '+r.status);
     if(current()) newServerId.value='';
    }
    if(['certificate','revoke','enable','disable'].includes(action)) {
     if(!id) return;
     if(!window.confirm(lang.value==='vi'?'Xác nhận thay đổi bảo mật máy chủ? Thay chứng chỉ hoặc vô hiệu hóa có thể làm gián đoạn tác vụ.':'Confirm server security change? Certificate changes or disabling may interrupt jobs.')) return;
     const certAction=action==='certificate'||action==='revoke';
     const endpoint=base+'/'+encodeURIComponent(id)+(certAction?'/certificate':'/enabled');
     const payload=action==='certificate'?{certificateBase64:certificateBase64.value.trim()}:{enabled:action==='enable'};
     const r=await fetch(endpoint,{method:action==='revoke'?'DELETE':'PUT',headers,body:action==='revoke'?undefined:JSON.stringify(payload),cache:'no-store'});
     if(!r.ok) throw Error('HTTP '+r.status);
     if(current()) certificateBase64.value='';
    }
    if(action==='delete') {
     if(!id || !window.confirm(lang.value==='vi'?'Xóa bản ghi máy chủ chưa kết nối này?':'Delete this unused server record?')) return;
     const r=await fetch(base+'/'+encodeURIComponent(id),{method:'DELETE',headers,cache:'no-store'});
     if(!r.ok){const d=await r.json().catch(()=>null);throw Error(d?.code||'HTTP '+r.status);}
    }
    if(action==='assign'||action==='remove') {
     if(!target||!id) return;
     if(action==='remove'&&!window.confirm(lang.value==='vi'?'Gỡ phân bổ máy chủ?':'Remove server assignment?')) return;
     const r=await fetch(tenantBase+'/'+encodeURIComponent(id),{method:'PUT',headers,body:JSON.stringify({assigned:action==='assign'}),cache:'no-store'});
     if(!r.ok) throw Error('HTTP '+r.status);
    }
    if(!current()) return;
    const r=await fetch(base,{headers,cache:'no-store'});
    if(!r.ok) throw Error('HTTP '+r.status);
    const data=await r.json();
    if(!current()) return;
    adminServers.value=data;
    if(target) {
     const a=await fetch(tenantBase,{headers,cache:'no-store'});
     if(!a.ok) throw Error('HTTP '+a.status);
     const assigned=await a.json();
     if(current()&&serverTenant.value===target) assignedServers.value=assigned;
    } else assignedServers.value=[];
   } catch(e) { if(current()) {serverError.value=explain(e,lang.value);adminServers.value=[];assignedServers.value=[];} }
   finally {if(current())serverBusy.value=false;}
  }
  const adminTenants=ref([]), tenantMembers=ref([]), tenantBusy=ref(false), tenantError=ref(''), newTenantId=ref(''), newTenantName=ref(''), selectedTenant=ref(''), selectedMember=ref('');
  let idempotencyKey = null, jobsGeneration = 0, metricsGeneration = 0, authGeneration = 0, resultGeneration = 0;
  watch([tenant, server, platform, name, hostname, port], () => { idempotencyKey = null; resultGeneration++; }, { flush:'sync' });
  watch(tenant, () => { githubSite.value='';githubView.value=null;githubTriggerToken.value=''; subscriptions.value=[];selectedSubscription.value=''; resetBackups(); resetDatabases(); resetSiteServices(); resetDomains(); resetOperations(); resetSettings(); jobsGeneration++; jobs.value=null; result.value=''; websiteGeneration++; websiteCatalog.value=null; websiteServers.value=[]; websiteBusy.value=false; websiteError.value=''; server.value=''; }, { flush:'sync' });
  watch([tenant, server], () => { metricsGeneration++; serverMetrics.value=null; }, { flush:'sync' });
  const authHeaders = () => ({ Authorization:`Bearer ${token.value}` });
  const gib = n => (n/1073741824).toFixed(2)+' GiB';
  fetch('/api/v1/health').then(r => { if(!r.ok) throw Error(); return r.json(); }).then(x => { status.value=x.status; deviceTrustDays.value=x.deviceTrustDays||0; version.value=x.version||''; websiteFirewallEnabled.value=x.websiteFirewall===true; signInOnly.value=x.signInOnly===true; mfaDisabled.value=x.mfaDisabled===true; mfaRequired.value=!mfaDisabled.value && (x.mfaRequired===true || signInOnly.value); }).catch(() => status.value='offline');
  async function loadMetrics() {
   metricsError.value=''; metrics.value=null; services.value=[];
   try {
    const headers={'X-ESC-Dev-Key':devKey.value};
    const [a,b]=await Promise.all([fetch('/api/v1/metrics/host',{headers}),fetch('/api/v1/metrics/services',{headers})]);
    if(!a.ok || !b.ok) throw Error('HTTP '+(!a.ok?a.status:b.status));
    metrics.value=await a.json(); services.value=await b.json();
   } catch(e) { metricsError.value=explain(e,lang.value); }
  }
  async function signIn() {
   if (signingIn.value) return;
   const generation=++authGeneration;
   signingIn.value=true; recoveryCodes.value=[]; mfaNotice.value=''; authError.value=''; token.value=''; principal.value=null;
   try {
    const response=await fetch('/api/v1/auth/login',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({username:username.value,password:password.value,rememberBrowser:!mfaDisabled.value&&remember.value&&!recoveryMode.value&&deviceTrustDays.value>0,totpCode:mfaDisabled.value||recoveryMode.value||!(mfaRequired.value||useMfa.value)?null:totpCode.value||null,recoveryCode:!mfaDisabled.value&&recoveryMode.value?recoveryCode.value||null:null})});
    if(response.status===401)throw Error(recoveryMode.value?'recovery':'login');
    if(!response.ok) throw Error('HTTP '+response.status);
    const body=await response.json();
    const {accessToken,deviceUntil:until}=body;
    if(generation!==authGeneration)return;
    rememberedUntil.value=until;
    setDeviceHint(!!until);
    remember.value=false;
    const me=await fetch('/api/v1/auth/me',{headers:{Authorization:`Bearer ${accessToken}`}});
    if(!me.ok) throw Error('HTTP '+me.status);
    const user=await me.json();
    if(generation!==authGeneration) return;
    mustChange.value=user.mustChangePassword===true||body.mustChangePassword===true;
    token.value=accessToken; saveSession(accessToken); principal.value=user; signInOnly.value=user.signInOnly===true; tenant.value=user.tenants[0] || ''; sessionNotice.value=''; beginSessionWatch(body); navigate(signInOnly.value||mustChange.value?'account':'home');
   } catch(e) { if(generation===authGeneration) { token.value=''; principal.value=null; authError.value=explain(e,lang.value); } }
   finally { if(generation===authGeneration) { password.value=''; totpCode.value=''; recoveryCode.value=''; signingIn.value=false; } }
  }
  function clearSession() { mustChange.value=false; tempTarget.value=null; forgetSession(); stopSessionWatch(); trustedDevices.value=[]; githubSite.value='';githubView.value=null;githubTriggerToken.value='';partnerClients.value=[];partnerSecret.value='';migrations.value=[];memberMappings.value=[]; subscriptions.value=[];selectedSubscription.value='';servicePlans.value=[];planError.value=''; resetBackups(); resetDatabases(); databaseServer.value='';serverDatabaseEngines.value=[];databaseAdminBusy.value=false;databaseAdminError.value=''; resetSiteServices(); sslSite.value='';sslView.value=null;sslBusy.value=false;sslError.value='';runtimeServer.value='';serverRuntimes.value=[];runtimeBusy.value=false;runtimeError.value='';newRuntimeKind.value='php';newRuntimeVersion.value=''; resetDomains(); resetOperations(); resetSettings(); websiteGeneration++; websiteCatalog.value=null; websiteServers.value=[]; websiteBusy.value=false; websiteError.value=''; auditEvents.value=null; auditAction.value=''; auditOutcome.value=''; auditBusy.value=false; auditError.value=''; recoveryBusy.value=false; recoveryResult.value=null; recoveryError.value=''; certificateServer.value=''; certificateBase64.value=''; navigate('account'); adminServers.value=[]; assignedServers.value=[]; serverBusy.value=false; serverError.value=''; newServerId.value=''; serverTenant.value=''; selectedServer.value=''; adminTenants.value=[]; tenantMembers.value=[]; tenantBusy.value=false; tenantError.value=''; newTenantId.value=''; newTenantName.value=''; selectedTenant.value=''; selectedMember.value=''; adminAccounts.value=[]; adminBusy.value=false; adminError.value=''; newUsername.value=''; newPassword.value=''; newRole.value='Customer'; selectedRoles.value={}; recoveryCodes.value=[]; recoveryCode.value=''; recoveryMode.value=false; useMfa.value=false; mfaSecret.value=''; mfaPassword.value=''; mfaCode.value=''; totpCode.value=''; mfaBusy.value=false; activeSessions.value=[]; authGeneration++; resultGeneration++; signingIn.value=false; jobsGeneration++; metricsGeneration++; token.value=''; principal.value=null; jobs.value=null; result.value=''; serverMetrics.value=null; idempotencyKey=null; }
  function rememberText(){
   const n=deviceTrustDays.value;
   return lang.value==='vi'
    ?'Ghi nhớ thiết bị này (tối đa '+n+' ngày): giữ đăng nhập, không cần nhập lại mật khẩu; mã MFA sẽ được hỏi lại khi hết hạn. Chỉ chọn trên máy của chính bạn.'
    :'Remember this device (up to '+n+' days): stay signed in without the password; the MFA code is asked again when it expires. Only choose this on your own computer.';
  }
  function warningText(){
   const left=Math.floor(sessionSeconds.value/60)+':'+String(sessionSeconds.value%60).padStart(2,'0');
   if(sessionCanExtend.value) return lang.value==='vi'?'Phiên đăng nhập sắp hết hạn sau '+left+'. Bạn sẽ bị đăng xuất tự động.':'Your session expires in '+left+'. You will be signed out automatically.';
   return lang.value==='vi'?'Phiên đạt giới hạn tối đa và sẽ kết thúc sau '+left+'. Hãy lưu công việc và đăng nhập lại.':'The session reached its hard limit and ends in '+left+'. Save your work and sign in again.';
  }
  function stopSessionWatch(){
   watcher.stop(); if(countdown){clearInterval(countdown);countdown=null;}
   sessionWarning.value=false; sessionExpiresAt.value=0; sessionMaxAt.value=0; sessionExtending.value=false; sessionExpiring=false;
  }
  const watcher=createSessionWatcher({
   onWarn:()=>{
    sessionWarning.value=true;
    const tick=()=>{sessionSeconds.value=remainingSeconds(Date.now(),sessionExpiresAt.value);};
    tick(); if(!countdown) countdown=setInterval(tick,1000);
   },
   onExpire:()=>endSession('expired')
  });
  function beginSessionWatch(body){
   const parsed=parseSession(body,Date.now());
   if(!parsed){stopSessionWatch();return;}
   idleMs=Math.max(60000,(Number(body.expiresIn)||1800)*1000);
   sessionExpiresAt.value=parsed.expiresAt; sessionMaxAt.value=parsed.maxAt; sessionCanExtend.value=parsed.canExtend;
   lastExtend=Date.now(); sessionWarning.value=false; sessionExpiring=false;
   if(countdown){clearInterval(countdown);countdown=null;}
   watcher.start(parsed.expiresAt);
  }
  // The session is over: renew it silently on a remembered device, otherwise sign out and say why.
  async function endSession(reason){
   if(loginAs.impersonation.value){loginAs.exit();return;}
   if(sessionExpiring||!token.value) return;
   sessionExpiring=true;
   if(deviceHint()&&await resumeDevice()) return;
   clearSession();
   sessionNotice.value=reason;
  }
  async function extendSession(manual=false){
   if(sessionExtending.value||!token.value) return;
   const generation=authGeneration, requestedToken=token.value;
   sessionExtending.value=true;
   try{
    const r=await fetch('/api/v1/auth/session/extend',{method:'POST',headers:authHeaders(),cache:'no-store'});
    if(generation!==authGeneration||requestedToken!==token.value) return;
    if(r.status===401) return; // fetch() already ended the session
    if(!r.ok) throw Error('HTTP '+r.status);
    beginSessionWatch(await r.json());
   }catch(e){ if(manual&&generation===authGeneration) authError.value=explain(e,lang.value); }
   finally{ if(generation===authGeneration) sessionExtending.value=false; }
  }
  // 403 is ambiguous (no permission vs. dead session), so ask the server once in a while.
  async function probeSession(){
   if(Date.now()-lastProbe<15000) return; lastProbe=Date.now();
   const requestedToken=token.value;
   try{
    const r=await globalThis.fetch('/api/v1/auth/me',{headers:{Authorization:'Bearer '+requestedToken},cache:'no-store'});
    if(r.status===401&&requestedToken===token.value) endSession('expired');
   }catch{}
  }
  function noteActivity(){
   const now=Date.now();
   if(!token.value||now-lastActivity<ACTIVITY_THROTTLE_MS) return;
   lastActivity=now;
   if(shouldAutoExtend({now,expiresAt:sessionExpiresAt.value,maxAt:sessionMaxAt.value,idleMs,lastActivity,lastExtend})) extendSession();
  }
  for(const name of ['pointerdown','keydown','wheel','touchstart']) globalThis.addEventListener?.(name,noteActivity,{passive:true,capture:true});
  globalThis.document?.addEventListener('visibilitychange',()=>{ if(globalThis.document.visibilityState==='visible'&&token.value){ watcher.check(); noteActivity(); } });
  // Open a session from the remembered-device cookie (no password; MFA is asked again when the device window ends).
  async function resumeDevice(){
   try{
    const r=await globalThis.fetch('/api/v1/auth/device/resume',{method:'POST',cache:'no-store'});
    if(!r.ok){ if(r.status===401){ setDeviceHint(false); rememberedUntil.value=null; } return false; }
    const body=await r.json();
    const me=await globalThis.fetch('/api/v1/auth/me',{headers:{Authorization:'Bearer '+body.accessToken},cache:'no-store'});
    if(!me.ok) return false;
    const user=await me.json();
    const same=principal.value&&principal.value.id===user.id;
    const keepPage=page.value, keepTenant=tenant.value;
    token.value=body.accessToken; saveSession(body.accessToken); principal.value=user; signInOnly.value=user.signInOnly===true; rememberedUntil.value=body.deviceUntil||null; sessionNotice.value='';
    if(same){ tenant.value=user.tenants.includes(keepTenant)?keepTenant:(user.tenants[0]||''); page.value=keepPage; } else { tenant.value=user.tenants[0]||''; navigate(signInOnly.value?'account':'home'); }
    beginSessionWatch(body);
    return true;
   }catch{ return false; }
  }
  async function loadDevices(){
   const generation=authGeneration, requestedToken=token.value;
   if(!requestedToken||!deviceTrustDays.value) return;
   try{
    const r=await fetch('/api/v1/auth/devices',{headers:authHeaders(),cache:'no-store'});
    if(!r.ok) throw Error('HTTP '+r.status);
    const data=await r.json();
    if(generation===authGeneration&&requestedToken===token.value) trustedDevices.value=data;
   }catch(e){ if(generation===authGeneration) authError.value=explain(e,lang.value); }
  }
  async function revokeDevice(device){
   const generation=authGeneration, requestedToken=token.value;
   try{
    const r=await fetch('/api/v1/auth/devices/'+encodeURIComponent(device.deviceId),{method:'DELETE',headers:authHeaders()});
    if(!r.ok&&r.status!==404) throw Error('HTTP '+r.status);
    if(generation!==authGeneration||requestedToken!==token.value) return;
    if(device.current){ setDeviceHint(false); rememberedUntil.value=null; }
    await loadDevices();
   }catch(e){ if(generation===authGeneration) authError.value=explain(e,lang.value); }
  }
  // While an administrator-issued temporary password is pending the server answers 401 to everything except the password change,
  // and the 401 handler would sign the user out before they could set the new password, so wait until it is changed.
  watch([principal,page,mustChange],([user,current,locked])=>{ if(user&&current==='account'&&!locked) loadDevices(); },{flush:'post'});
  // A page reload drops the in-memory token; a remembered device brings the session back.
  // The token of a normal sign-in is kept in sessionStorage (this tab only) and reopened through the server; if that
  // fails the remembered-device cookie is tried, and only then does the user see the sign-in form.
  (async()=>{
   try{
    const r=await restoreSession();
    if(r.state==='ok'&&!principal.value&&!token.value){
     mustChange.value=r.user.mustChangePassword===true;
     token.value=r.token; principal.value=r.user; signInOnly.value=r.user.signInOnly===true; tenant.value=r.user.tenants?.[0]||''; sessionNotice.value='';
     navigate(signInOnly.value||mustChange.value?'account':'home');
     beginSessionWatch(r.body);
     return;
    }
    if(r.state==='rejected'&&!deviceHint()) sessionNotice.value='expired';
   }catch{}
   finally{ restoring.value=false; }
   if(deviceHint()) resumeDevice().then(ok=>{ if(!ok&&!principal.value&&!deviceHint()) sessionNotice.value='device'; });
  })();
  async function signOut(forget=false) {
   if(loginAs.impersonation.value) await loginAs.exit();
   const previous=token.value;
   clearSession();
   setDeviceHint(false); rememberedUntil.value=null; sessionNotice.value='';
   if(!previous) return;
   const generation=authGeneration;
   try {
    const r=await fetch('/api/v1/auth/logout',{method:'POST',headers:{Authorization:'Bearer '+previous,...(forget===true?{'X-ESC-Forget-Browser':'1'}:{})}});
    if(!r.ok && r.status!==401) throw Error('HTTP '+r.status);
   } catch(e) { if(generation===authGeneration) authError.value=lang.value==='vi'?'Đã đăng xuất cục bộ; chưa xác nhận thu hồi phiên trên máy chủ.':'Signed out locally; server revocation not confirmed.'; }
  }
  async function configureMfa(confirm) {
   if(mfaBusy.value || !token.value) return;
   const generation=authGeneration, requestedToken=token.value;
   mfaBusy.value=true; authError.value=''; mfaNotice.value='';
   try {
    const r=await fetch('/api/v1/auth/mfa/'+(confirm?'confirm':'begin'),{method:'POST',headers:{...authHeaders(),'Content-Type':'application/json'},cache:'no-store',body:JSON.stringify({username:username.value,password:mfaPassword.value,totpCode:confirm?mfaCode.value:null})});
    if(r.status===401)throw Error('mfa');
    if(!r.ok) throw Error('HTTP '+r.status);
    if(generation!==authGeneration || requestedToken!==token.value) return;
    if(confirm) {
     const data=await r.json();
     if(generation!==authGeneration || requestedToken!==token.value) return;
     clearSession();
     recoveryCodes.value=Array.isArray(data.recoveryCodes)?data.recoveryCodes:[];
     mfaNotice.value=lang.value==='vi'?'Đã kích hoạt MFA. Vui lòng đăng nhập lại bằng mã mới.':'MFA enabled. Sign in again with a fresh code.';
    } else {
     const data=await r.json();
     if(generation===authGeneration && requestedToken===token.value) mfaSecret.value=data.secret;
    }
   } catch(e) { if(generation===authGeneration) authError.value=explain(e,lang.value); }
   finally { if(generation===authGeneration) { mfaBusy.value=false; mfaPassword.value=''; mfaCode.value=''; } }
  }
  async function adminRequest(path='', method='GET', body=null) {
   if(adminBusy.value || principal.value?.role!=='Admin') return;
   const generation=authGeneration, requestedToken=token.value;
   const current=()=>generation===authGeneration && requestedToken===token.value;
   adminBusy.value=true; adminError.value='';
   const headers={Authorization:'Bearer '+requestedToken,'Content-Type':'application/json'};
   try {
    if(method!=='GET') {
     const response=await fetch('/api/v1/admin/accounts'+path,{method,headers,body:JSON.stringify(body),cache:'no-store'});
     if(!response.ok) throw Error('HTTP '+response.status);
     if(!current()) return;
     if(method==='POST') { newUsername.value=''; newPassword.value=''; newRole.value='Customer'; }
    }
    const r=await fetch('/api/v1/admin/accounts',{headers,cache:'no-store'});
    if(!r.ok) throw Error('HTTP '+r.status);
    const data=await r.json();
    if(current()) {
     adminAccounts.value=data;
     selectedRoles.value=Object.fromEntries(data.map(a=>[a.accountId,a.role]));
     return true;
    }
   } catch(e) {
    if(current()) { adminError.value=explain(e,lang.value); adminAccounts.value=[]; selectedRoles.value={}; }
   } finally {
    if(current()) { adminBusy.value=false; newPassword.value=''; }
   }
  }
  function createAccount() {
   return adminRequest('','POST',{username:newUsername.value,password:newPassword.value,role:newRole.value});
  }
  function assignResellerAccess(accountId){
   selectedTenant.value='';
   tenantMembers.value=[];
   selectedMember.value=accountId;
   navigate('tenants');
   adminRequest();tenantRequest('list');
  }
  function changeRole(account) {
   if(!window.confirm(lang.value==='vi'?'Đổi vai trò sẽ thu hồi phiên và xóa phân quyền khách hàng cũ. Tiếp tục?':'Changing role revokes sessions and clears customer assignments. Continue?')) return;
   return adminRequest('/'+encodeURIComponent(account.accountId)+'/role','PUT',{role:selectedRoles.value[account.accountId]});
  }
  function toggleAccount(account) {
   if(!window.confirm(lang.value==='vi'?'Xác nhận thay đổi trạng thái tài khoản?':'Confirm account state change?')) return;
   return adminRequest('/'+encodeURIComponent(account.accountId)+'/enabled','PUT',{enabled:!account.enabled});
  }
  async function loadCustomers(){
   if(customerBusy.value||principal.value?.role!=='Admin')return;
   const generation=authGeneration,requestedToken=token.value;
   const current=()=>generation===authGeneration&&requestedToken===token.value;
   customerBusy.value=true;customerError.value='';
   try{
    const r=await fetch('/api/v1/admin/customers',{headers:{Authorization:'Bearer '+requestedToken},cache:'no-store'});
    if(!r.ok)throw Error('HTTP '+r.status);
    const data=await r.json();
    if(current())customers.value=data;
   }catch(e){if(current()){customerError.value=explain(e,lang.value);customers.value=[];}}
   finally{if(current())customerBusy.value=false;}
  }
  function manageSubscription(row){
   if(!row.tenantId)return;
   tenant.value=row.tenantId;
   selectedSubscription.value=row.subscriptionId;
   navigate('websites');
  }
  function openSubscriptionSite(row,toolId,siteId){
   if(!row.tenantId)return;
   tenant.value=row.tenantId;
   selectedSubscription.value=row.subscriptionId;
   openSite(toolId,siteId);
  }
  function openDomainManagement(row,target){
   tenant.value=row.tenantId;
   if(target==='websites')navigate(target);
   else openSite(target,row.siteId);
  }
  function startCustomerFromDomains(draft){
   activeCustomer.value=null;
   customerDomainDraft.value=draft;
   customerFormOpen.value=true;
   navigate('accounts');
  }
  function openCustomer(row){
   if(row.tenantId)activeCustomer.value=row;
  }
  function closeCustomer(){
   activeCustomer.value=null;
   loadCustomers();
  }
  function manageCustomerSite(){
   tenant.value=activeCustomer.value.tenantId;
   navigate('websites');
  }
  function manageCustomerAccess(){
   if(tenantBusy.value)return;
   selectedTenant.value=activeCustomer.value.tenantId;
   tenantMembers.value=[];
   selectedMember.value='';
   navigate('tenants');
   tenantRequest('members');
  }
  watch(token,()=>{customers.value=[];customerBusy.value=false;customerError.value='';customerSearch.value='';customerFormOpen.value=false;activeCustomer.value=null;customerDomainDraft.value=null;custSel.value=[];custStatusMenu.value=false;custStatusDialog.value=null;custStatusResults.value=[];custRemoveOpen.value=false;custRemoveConfirm.value=false;custConvertOpen.value=false;custMoveOpen.value=false;},{flush:'sync'});
  watch([page,token],([currentPage,currentToken])=>{if(currentPage==='accounts'&&currentToken)loadCustomers();},{flush:'post'});
  async function tenantRequest(action, memberId=null) {
   if(tenantBusy.value || principal.value?.role!=='Admin') return;
   const generation=authGeneration, requestedToken=token.value, requestedTenant=selectedTenant.value;
   const current=()=>generation===authGeneration && requestedToken===token.value;
   const headers={Authorization:'Bearer '+requestedToken,'Content-Type':'application/json'};
   tenantBusy.value=true; tenantError.value='';
   const base='/api/v1/admin/tenants';
   try {
    if(action==='create') {
     const response=await fetch(base,{method:'POST',headers,body:JSON.stringify({tenantId:newTenantId.value,displayName:newTenantName.value}),cache:'no-store'});
     if(!response.ok) throw Error('HTTP '+response.status);
     if(!current()) return;
     selectedTenant.value=newTenantId.value; newTenantId.value=''; newTenantName.value=''; tenantMembers.value=[];
    }
    if(action==='assign' || action==='remove') {
     if(!requestedTenant || !memberId) return;
     const response=await fetch(base+'/'+encodeURIComponent(requestedTenant)+'/members/'+encodeURIComponent(memberId),{method:'PUT',headers,body:JSON.stringify({assigned:action==='assign'}),cache:'no-store'});
     if(!response.ok) throw Error('HTTP '+response.status);
     if(!current()) return;
    }
    if(action==='list' || action==='create') {
     const response=await fetch(base,{headers,cache:'no-store'});
     if(!response.ok) throw Error('HTTP '+response.status);
     const data=await response.json();
     if(!current()) return;
     adminTenants.value=data;
    }
    const target=selectedTenant.value;
    if(target) {
     const response=await fetch(base+'/'+encodeURIComponent(target)+'/members',{headers,cache:'no-store'});
     if(!response.ok) throw Error('HTTP '+response.status);
     const data=await response.json();
     if(current() && selectedTenant.value===target) tenantMembers.value=data;
    } else if(current()) tenantMembers.value=[];
   } catch(e) { if(current()) { tenantError.value=explain(e,lang.value); tenantMembers.value=[]; } }
   finally { if(current()) tenantBusy.value=false; }
  }
  function changeMembership(action, memberId) {
   if(!window.confirm(lang.value==='vi'?'Thay đổi quyền khách hàng sẽ thu hồi phiên của tài khoản. Tiếp tục?':'Changing customer membership revokes account sessions. Continue?')) return;
   return tenantRequest(action,memberId);
  }
  async function loadAudit() {
   if(auditBusy.value || principal.value?.role!=='Admin') return;
   const generation=authGeneration, requestedToken=token.value;
   const current=()=>generation===authGeneration && requestedToken===token.value;
   auditBusy.value=true; auditError.value=''; auditEvents.value=null;
   const query=new URLSearchParams({limit:'100'});
   if(auditAction.value.trim()) query.set('action',auditAction.value.trim());
   if(auditOutcome.value) query.set('outcome',auditOutcome.value);
   try {
    const response=await fetch('/api/v1/admin/audit?'+query,{headers:{Authorization:'Bearer '+requestedToken},cache:'no-store'});
    if(!response.ok) throw Error('HTTP '+response.status);
    const data=await response.json();
    if(current()) auditEvents.value=data;
   } catch(e) {if(current()) auditError.value=explain(e,lang.value);}
   finally {if(current()) auditBusy.value=false;}
  }
  async function recoverExpiredJobs() {
   if(recoveryBusy.value || principal.value?.role!=='Admin') return;
   if(!window.confirm(lang.value==='vi'?'Chuyển tối đa 100 tác vụ hết hạn sang trạng thái cần kiểm tra? Không tự động chạy lại IIS.':'Quarantine up to 100 expired jobs? IIS jobs will not be replayed automatically.')) return;
   const generation=authGeneration, requestedToken=token.value;
   const current=()=>generation===authGeneration && requestedToken===token.value;
   recoveryBusy.value=true; recoveryError.value=''; recoveryResult.value=null;
   try {
    const response=await fetch('/api/v1/admin/jobs/recover-expired',{method:'POST',headers:{Authorization:'Bearer '+requestedToken},cache:'no-store'});
    if(!response.ok) throw Error('HTTP '+response.status);
    const data=await response.json();
    if(current()) recoveryResult.value=data.recovered;
   } catch(e) {if(current()) recoveryError.value=explain(e,lang.value);}
   finally {if(current()) recoveryBusy.value=false;}
  }
  async function loadSessions() {
   const generation=authGeneration, requestedToken=token.value;
   try {
    const r=await fetch('/api/v1/auth/sessions',{headers:authHeaders(),cache:'no-store'});
    if(!r.ok) throw Error('HTTP '+r.status);
    const data=await r.json();
    if(generation===authGeneration && requestedToken===token.value) activeSessions.value=data;
   } catch(e) { if(generation===authGeneration) authError.value=explain(e,lang.value); }
  }
  async function revokeSession(session) {
   const generation=authGeneration, requestedToken=token.value;
   try {
    const r=await fetch('/api/v1/auth/sessions/'+encodeURIComponent(session.sessionId),{method:'DELETE',headers:authHeaders()});
    if(!r.ok) throw Error('HTTP '+r.status);
    if(generation!==authGeneration || requestedToken!==token.value) return;
    if(session.current) clearSession(); else await loadSessions();
   } catch(e) { if(generation===authGeneration) authError.value=explain(e,lang.value); }
  }
  async function validate() {
   try {
    const r=await fetch('/api/v1/validate/site',{method:'POST',headers:{'Content-Type':'application/json','X-ESC-Dev-Key':devKey.value},body:JSON.stringify({name:name.value,hostname:hostname.value,port:Number(port.value)})});
    result.value=r.ok?(lang.value==='vi'?'Thông tin website hợp lệ.':'Website details are valid.'):explain('HTTP '+r.status,lang.value,'key');
   } catch { result.value=messages[lang.value].failure; }
  }
  async function sslSettings(siteId, enabled=null) {
   if(!token.value||!tenant.value||!siteId||sslBusy.value)return;
   const requestedTenant=tenant.value,requestedToken=token.value;
   sslView.value=null;sslSite.value=siteId;sslBusy.value=true;sslError.value='';
   const endpoint='/api/v1/tenants/'+encodeURIComponent(requestedTenant)+'/websites/'+encodeURIComponent(siteId)+'/ssl';
   try{
    if(enabled!==null){
     const r=await fetch(endpoint,{method:'PUT',headers:{Authorization:'Bearer '+requestedToken,'Content-Type':'application/json'},body:JSON.stringify({enabled}),cache:'no-store'});
     if(!r.ok)throw Error('HTTP '+r.status);
    }
    const r=await fetch(endpoint,{headers:{Authorization:'Bearer '+requestedToken},cache:'no-store'});
    if(!r.ok)throw Error('HTTP '+r.status);
    const data=await r.json();if(requestedTenant===tenant.value&&requestedToken===token.value&&sslSite.value===siteId)sslView.value=data;
    httpsRedirect.value=null;httpsRedirectError.value='';
    try{const h=await fetch(endpoint.replace(/\/ssl$/,'/https-redirect'),{headers:{Authorization:'Bearer '+requestedToken},cache:'no-store'});if(h.ok&&sslSite.value===siteId)httpsRedirect.value=await h.json();}catch{/* optional panel */}
   }catch(e){if(requestedTenant===tenant.value&&requestedToken===token.value)sslError.value=explain(e,lang.value);}
   finally{if(requestedTenant===tenant.value&&requestedToken===token.value)sslBusy.value=false;}
  }
  async function toggleHttpsRedirect(siteId,enabled) {
   if(!token.value||!tenant.value||!siteId||httpsRedirectBusy.value)return;
   httpsRedirectBusy.value=true;httpsRedirectError.value='';
   const base='/api/v1/tenants/'+encodeURIComponent(tenant.value)+'/websites/'+encodeURIComponent(siteId)+'/https-redirect';
   try{
    const r=await fetch(base,{method:'PUT',headers:{Authorization:'Bearer '+token.value,'Content-Type':'application/json'},body:JSON.stringify({enabled}),cache:'no-store'});
    if(r.status===501)throw Object.assign(Error('off'),{code:'https_redirect_off'});
    if(r.status===409)throw Object.assign(Error('conflict'),{code:'https_redirect_conflict'});
    if(!r.ok)throw Error('HTTP '+r.status);
    const g=await fetch(base,{headers:{Authorization:'Bearer '+token.value},cache:'no-store'});
    if(g.ok)httpsRedirect.value=await g.json();
   }catch(e){httpsRedirectError.value=e.code==='https_redirect_off'?(lang.value==='vi'?'Tính năng chuyển hướng HTTPS đang tắt trên máy chủ panel.':'HTTPS redirect is switched off on the panel server.'):e.code==='https_redirect_conflict'?(lang.value==='vi'?'Cần chứng chỉ còn hạn do hệ thống phát hành, hoặc đang có một thay đổi khác chờ xử lý. Thử lại sau.':'Needs an issued, unexpired certificate, or another change is still pending. Try again later.'):explain(e,lang.value);}
   finally{httpsRedirectBusy.value=false;}
  }
  async function runtimeAdmin(serverId, save=false, capability=null) {
   if(principal.value?.role!=='Admin'||!token.value||runtimeBusy.value)return;
   runtimeServer.value=serverId;runtimeBusy.value=true;runtimeError.value='';
   const endpoint='/api/v1/admin/servers/'+encodeURIComponent(serverId)+'/runtimes';
   try{
    if(save){
     const kind=capability?.runtimeKind||newRuntimeKind.value, version=capability?capability.runtimeVersion:(newRuntimeKind.value==='php'?newRuntimeVersion.value.trim():null), enabled=capability?!capability.enabled:true;
     const r=await fetch(endpoint,{method:'PUT',headers:{...authHeaders(),'Content-Type':'application/json'},body:JSON.stringify({kind,version:version||null,enabled}),cache:'no-store'});
     if(!r.ok)throw Error('HTTP '+r.status);
     newRuntimeVersion.value='';
    }
    const r=await fetch(endpoint,{headers:authHeaders(),cache:'no-store'});
    if(!r.ok)throw Error('HTTP '+r.status);
    serverRuntimes.value=await r.json();
   }catch(e){runtimeError.value=explain(e,lang.value);serverRuntimes.value=[];}
   finally{runtimeBusy.value=false;}
  }
  async function hostingSettings(siteId, save=false) {
   if(!token.value||!tenant.value||!siteId||settingsBusy.value) return;
   if(settingsSite.value!==siteId){resetSettings();settingsSite.value=siteId;}
   const requestedTenant=tenant.value, requestedToken=token.value, base='/api/v1/tenants/'+encodeURIComponent(requestedTenant)+'/websites/'+encodeURIComponent(siteId), endpoint=base+'/settings';
   settingsBusy.value=true;settingsError.value='';
   try{
    if(save){
     if(!window.confirm(lang.value==='vi'?'Website phải được Stop trước khi Agent áp dụng Hosting Settings. Tiếp tục?':'The website must be stopped before the Agent applies Hosting Settings. Continue?')) return;
     const response=await fetch(endpoint,{method:'PUT',headers:{Authorization:'Bearer '+requestedToken,'Content-Type':'application/json'},cache:'no-store',body:JSON.stringify({documentRoot:documentRoot.value,runtimeKind:runtimeKind.value,runtimeVersion:runtimeKind.value==='php'?runtimeVersion.value.trim():null,cpuLimitPercent:Number(cpuLimitPercent.value),privateMemoryMb:Number(privateMemoryMb.value)})});
     if(!response.ok) throw Error('HTTP '+response.status);
    }
    const response=await fetch(endpoint,{headers:{Authorization:'Bearer '+requestedToken},cache:'no-store'});
    if(!response.ok) throw Error('HTTP '+response.status);
    const data=await response.json();
    const runtimeResponse=await fetch(base+'/runtimes',{headers:{Authorization:'Bearer '+requestedToken},cache:'no-store'}); if(!runtimeResponse.ok) throw Error('HTTP '+runtimeResponse.status); const runtimeData=await runtimeResponse.json();
    if(requestedTenant===tenant.value&&requestedToken===token.value&&settingsSite.value===siteId){
     runtimeOptions.value=runtimeData; documentRoot.value=data.documentRoot;runtimeKind.value=data.runtimeKind;runtimeVersion.value=data.runtimeVersion||'';cpuLimitPercent.value=data.cpuLimitPercent;privateMemoryMb.value=data.privateMemoryMb;
     if(save) await websiteOperation(siteId);
    }
   }catch(e){if(requestedTenant===tenant.value&&requestedToken===token.value&&settingsSite.value===siteId)settingsError.value=explain(e,lang.value);}
   finally{if(requestedTenant===tenant.value&&requestedToken===token.value&&settingsSite.value===siteId)settingsBusy.value=false;}
  }
  async function retentionRequest(siteId,action=null) {
   if(!token.value||!tenant.value||!siteId||retentionBusy.value)return;
   const tenantId=tenant.value, auth=token.value;
   const endpoint='/api/v1/tenants/'+encodeURIComponent(tenantId)+'/websites/'+encodeURIComponent(siteId)+'/retention';
   retentionSite.value=siteId;retentionBusy.value=true;retentionError.value='';
   try{
    if(action){
     const phrase=(action==='reactivate'?'REACTIVATE ':action==='request-purge'?'PURGE ':action==='approve-purge'?'APPROVE PURGE ':'CANCEL PURGE ')+siteId;
     const confirmation=window.prompt((lang.value==='vi'?'Nhập chính xác để xác nhận: ':'Type the exact confirmation: ')+phrase);
     if(confirmation===null)return;
     if(confirmation!==phrase)throw Error(lang.value==='vi'?'Chuỗi xác nhận không khớp':'Confirmation does not match');
     const response=await fetch(endpoint+'/'+action,{method:'POST',headers:{Authorization:'Bearer '+auth,'Content-Type':'application/json'},body:JSON.stringify({confirmation}),cache:'no-store'});
     if(!response.ok)throw Error('HTTP '+response.status);
    }
    const response=await fetch(endpoint,{headers:{Authorization:'Bearer '+auth},cache:'no-store'});
    if(!response.ok)throw Error('HTTP '+response.status);
    const view=await response.json();
    const preflightResponse=await fetch(endpoint+'/preflight',{headers:{Authorization:'Bearer '+auth},cache:'no-store'});
    if(!preflightResponse.ok)throw Error('Preflight HTTP '+preflightResponse.status);
    const preflight=await preflightResponse.json();
    if(tenant.value===tenantId&&token.value===auth&&retentionSite.value===siteId){
      retentionView.value=view;retentionPreflight.value=preflight;
    }
   }catch(e){if(tenant.value===tenantId&&token.value===auth)retentionError.value=explain(e,lang.value);}
   finally{if(tenant.value===tenantId&&token.value===auth)retentionBusy.value=false;}
  }
  async function websiteOperation(siteId, kind=null) {
   if(!token.value||!tenant.value||!siteId||operationBusy.value) return;
   if(operationSite.value!==siteId){resetOperations();operationSite.value=siteId;}
   const generation=++operationGeneration, requestedTenant=tenant.value, requestedToken=token.value;
   const current=()=>generation===operationGeneration&&requestedTenant===tenant.value&&requestedToken===token.value&&operationSite.value===siteId;
   const endpoint='/api/v1/tenants/'+encodeURIComponent(requestedTenant)+'/websites/'+encodeURIComponent(siteId)+'/operations';
   const headers={Authorization:'Bearer '+requestedToken,'Content-Type':'application/json'};
   operationBusy.value=true;operationError.value='';
   try{
    if(kind){
     const confirmText=kind==='removeIis'
      ? (lang.value==='vi'?'Gỡ website khỏi IIS? File, database, backup và certificate sẽ được GIỮ LẠI để tránh mất dữ liệu.':'Remove this website from IIS? Files, databases, backups and certificates will be PRESERVED to prevent data loss.')
      : ((lang.value==='vi'?'Xác nhận thao tác ':'Confirm operation ')+stateLabel(kind,lang.value)+'?');
     if(!window.confirm(confirmText)) return;
     const response=await fetch(endpoint,{method:'POST',headers:{...headers,'Idempotency-Key':crypto.randomUUID()},body:JSON.stringify({kind}),cache:'no-store'});
     if(!response.ok) throw Error('HTTP '+response.status);
    }
    const response=await fetch(endpoint,{headers,cache:'no-store'});
    if(!response.ok) throw Error('HTTP '+response.status);
    const data=await response.json();
    if(current()) operations.value=data;
   }catch(e){if(current()){operationError.value=explain(e,lang.value);operations.value=null;}}
   finally{if(current())operationBusy.value=false;}
  }
  async function domainRequest(siteId, reserve=false) {
   if(!token.value||!tenant.value||!siteId||domainBusy.value) return;
   if(domainSite.value!==siteId) {resetDomains();domainSite.value=siteId;}
   const generation=++domainGeneration, requestedTenant=tenant.value, requestedToken=token.value;
   const current=()=>generation===domainGeneration&&requestedTenant===tenant.value&&requestedToken===token.value&&domainSite.value===siteId;
   const endpoint='/api/v1/tenants/'+encodeURIComponent(requestedTenant)+'/websites/'+encodeURIComponent(siteId)+'/domains';
   const headers={Authorization:'Bearer '+requestedToken,'Content-Type':'application/json'};
   domainBusy.value=true;domainError.value='';
   try {
    if(reserve) {
     const response=await fetch(endpoint,{method:'POST',headers,body:JSON.stringify({hostname:domainHost.value.trim(),kind:domainKind.value}),cache:'no-store'});
     if(!response.ok) throw Error('HTTP '+response.status);
     if(!current()) return;
     domainHost.value='';
    }
    const response=await fetch(endpoint,{headers,cache:'no-store'});
    if(!response.ok) throw Error('HTTP '+response.status);
    const data=await response.json();
    if(current()) domains.value=data;
   } catch(e) {if(current()) {domainError.value=explain(e,lang.value);domains.value=null;}}
   finally {if(current())domainBusy.value=false;}
  }
  function encodeBytes(bytes){let binary='';for(const b of bytes)binary+=String.fromCharCode(b);return btoa(binary);}
  function decodeBytes(value){return Uint8Array.from(atob(value),c=>c.charCodeAt(0));}
  function serviceBase(){return '/api/v1/tenants/'+encodeURIComponent(tenant.value)+'/websites/'+encodeURIComponent(serviceSite.value);}
  async function ensureServiceWebsites(){if(!tenant.value)return false;if(websiteCatalog.value===null)await loadWebsites();return Array.isArray(websiteCatalog.value);}
  const listing=ref(null), fileNotice=ref(''), readPath=ref('');
  let fileController;
  watch([serviceSite,tenant,token,page],()=>{
   fileController?.abort();fileController=null;
   fileBusy.value=false;fileOps.value=[];fileError.value='';fileNotice.value='';
   listing.value=null;readPath.value='';fileResultText.value='';
  },{flush:'sync'});

  async function runFiles(task){
   if(page.value!=='files'||!token.value||!serviceSite.value||fileBusy.value||
      !websiteCatalog.value?.some(w=>w.siteId===serviceSite.value))return;
   const controller=new AbortController(),base=serviceBase()+'/files';
   fileController=controller;
   const request=async (suffix='',body)=>{
    const r=await fetch(base+suffix,{signal:controller.signal,cache:'no-store',
     headers:{...authHeaders(),'Content-Type':'application/json'},
     method:body?'POST':'GET',body:body?JSON.stringify(body):undefined});
    if(!r.ok)throw Error('HTTP '+r.status);
    const data=await r.json();
    controller.signal.throwIfAborted();
    return data;
   };
   fileBusy.value=true;fileError.value='';fileNotice.value='';
   try{return await task(request,controller.signal);}
   catch(e){if(!controller.signal.aborted){fileNotice.value='';fileError.value=explain(e,lang.value);}}
   finally{if(fileController===controller){fileBusy.value=false;fileController=null;}}
  }
  function loadFileOps(){
   return runFiles(async (request,signal)=>{const ops=await request();if(!signal.aborted)fileOps.value=ops;});
  }
  async function showResult(request,op,signal,download=false){
   const data=await request('/'+encodeURIComponent(op.operationId)+'/result');
   if(signal.aborted)return;
   if(typeof data.contentBase64!=='string')throw Error('Invalid file result');
   const bytes=decodeBytes(data.contentBase64);
   if(download)return bytes;
   let decoded;
   readPath.value='';fileResultText.value='';
   try{
    decoded=new TextDecoder('utf-8',{fatal:true,ignoreBOM:true}).decode(bytes);
    if(decoded.includes('\0'))throw Error('Binary file');
   }catch(e){
    if(op.kind!=='read')throw e;
    fileError.value=lang.value==='vi'?'Chỉ xem và chỉnh sửa được tệp văn bản UTF-8.':'Only UTF-8 text files can be previewed and edited.';
    return;
   }
   if(op.kind==='list'){
    const entries=JSON.parse(decoded);
    if(!Array.isArray(entries))throw Error('Invalid directory');
    listing.value={path:op.relativePath,entries:entries.sort((a,b)=>a.type.localeCompare(b.type)||a.name.localeCompare(b.name))};
   }else{
    readPath.value=op.relativePath;
    fileResultText.value=decoded;
   }
  }
  function loadFileResult(op){return runFiles((request,signal)=>showResult(request,op,signal));}
  const uploadChunkRetries=3,uploadChunkParallel=3;
  const uploadProgress=ref(null);
  function cancelFileUpload(){
   if(!uploadProgress.value)return;
   fileController?.abort();
   fileNotice.value=lang.value==='vi'?'Đã hủy tải lên.':'Upload cancelled.';
  }
  async function sha256Hex(buffer){return Array.from(new Uint8Array(await crypto.subtle.digest('SHA-256',buffer)),b=>b.toString(16).padStart(2,'0')).join('');}
  async function uploadErrorCode(response){
   const data=await response.json().catch(()=>null);
   return typeof data?.code==='string'?data.code:'HTTP '+response.status;
  }
  // Large files go to the panel in 4 MiB pieces (each checked with SHA-256) and the Windows Agent then pulls them as a stream.
  async function chunkedUpload(relativePath,file,signal){
   const vi=lang.value==='vi',base=serviceBase()+'/files/uploads',json={...authHeaders(),'Content-Type':'application/json'};
   const started=await fetch(base,{method:'POST',signal,cache:'no-store',headers:json,body:JSON.stringify({relativePath,sizeBytes:file.size})});
   if(!started.ok)throw Error(await uploadErrorCode(started));
   const session=await started.json(),uploadId=session.uploadId,{chunkBytes,chunkCount}=session;
   // Sign-in sessions last 10 minutes; this ticket only covers this one upload, so a long transfer is not cut short.
   const ticket={'X-Upload-Ticket':session.ticket};
   const pending=[],received=new Set(session.receivedChunks||[]);
   for(let i=0;i<chunkCount;i++)if(!received.has(i))pending.push(i);
   let doneBytes=received.size*chunkBytes,finished=false;
   const report=()=>{
    const shown=Math.min(doneBytes,file.size);
    uploadProgress.value={name:file.name,percent:Math.floor(shown*100/file.size)};
    fileNotice.value=(vi?'Đang tải lên ':'Uploading ')+uploadProgress.value.percent+'% · '+file.name;
   };
   report();
   async function sendChunk(index){
    const start=index*chunkBytes,piece=file.slice(start,Math.min(start+chunkBytes,file.size));
    const data=await piece.arrayBuffer(),digest=await sha256Hex(data);
    for(let attempt=1;;attempt++){
     signal.throwIfAborted();
     let r=null;
     try{
      r=await fetch(base+'/'+encodeURIComponent(uploadId)+'/chunks/'+index,{method:'PUT',signal,cache:'no-store',
       headers:{...ticket,'Content-Type':'application/octet-stream','X-Chunk-Sha256':digest},body:data});
     }catch(e){if(signal.aborted||attempt>=uploadChunkRetries)throw e;}
     if(r?.ok)return data.byteLength;
     if(r&&(!(r.status>=500||[408,422,429].includes(r.status))||attempt>=uploadChunkRetries))throw Error(await uploadErrorCode(r));
     await new Promise(resolve=>setTimeout(resolve,500*attempt));
    }
   }
   try{
    const workers=Array.from({length:Math.min(uploadChunkParallel,pending.length)},async()=>{
     while(pending.length){const index=pending.shift();doneBytes+=await sendChunk(index);report();}
    });
    await Promise.all(workers);
    signal.throwIfAborted();
    uploadProgress.value=null;
    fileNotice.value=vi?'Đang xác minh tệp trên máy chủ panel…':'Verifying the file on the panel server…';
    const completed=await fetch(base+'/'+encodeURIComponent(uploadId)+'/complete',{method:'POST',signal,cache:'no-store',headers:ticket});
    if(!completed.ok)throw Error(await uploadErrorCode(completed));
    finished=true;
    return (await completed.json()).operationId;
   }finally{
    uploadProgress.value=null;
    if(!finished)fetch(base+'/'+encodeURIComponent(uploadId),{method:'DELETE',cache:'no-store',headers:ticket,keepalive:true}).catch(()=>{});
   }
  }
  function queueFileOp(kind,relativePath,{destinationPath=null,content='',bytes=null,file=null,download=false}={}){
   const vi=lang.value==='vi';
   return runFiles(async(request,signal)=>{
    let operationId;
    if(kind==='upload'&&file){
     operationId=await chunkedUpload(relativePath,file,signal);
    }else{
     const contentBase64=kind==='upload'?encodeBytes(bytes):kind==='write'?encodeBytes(new TextEncoder().encode(content)):null;
     const body={kind,relativePath,destinationPath,contentBase64};
     ({operationId}=await request('',body));
    }
    if(signal.aborted)return;
    if(!operationId)throw Error('Missing operation ID');
    fileNotice.value=vi?'Đang chờ Windows Agent…':'Waiting for Windows Agent…';
    readPath.value='';fileResultText.value='';
    // A staged upload also has to be copied to the Windows server, so allow up to 30 minutes.
    const attempts=file?900:16;
    for(let attempt=0;attempt<attempts;attempt++){
     if(attempt)await new Promise(resolve=>setTimeout(resolve,2000));
     if(signal.aborted)return;
     let ops;
     try{ops=await request();}
     catch(e){
      if(file&&String(e?.message)==='HTTP 401'){
       fileNotice.value=vi?'Tệp đã gửi xong và đang được Agent xử lý, nhưng phiên đăng nhập đã hết hạn. Đăng nhập lại và kiểm tra lịch sử tác vụ.':'The file was sent and the Agent is processing it, but your sign-in expired. Sign in again and check the task history.';
       return;
      }
      throw e;
     }
     if(signal.aborted)return;
     fileOps.value=ops;
     const op=ops.find(o=>o.operationId===operationId);
     if(!op||['queued','leased','pending','running'].includes(op.state))continue;
     fileNotice.value='';
     if(op.state!=='succeeded')throw Error(op.errorCode||op.state);
     if(download)return await showResult(request,op,signal,true);
     if(kind==='list'||kind==='read')await showResult(request,op,signal);
     else fileNotice.value=vi?'Đã hoàn tất thao tác.':'Operation completed.';
     return true;
    }
    fileNotice.value=vi?'Chưa xác định kết quả. Kiểm tra lịch sử trước khi gửi lại.':'Result unknown. Check history before resubmitting.';
   });
  }
  async function transferRequest(save=false){
   if(!serviceSite.value||transferBusy.value)return;transferBusy.value=true;transferError.value='';
   try{
    const endpoint=serviceBase()+'/transfer-access';
    if(save){const r=await fetch(endpoint,{method:'PUT',headers:{...authHeaders(),'Content-Type':'application/json'},body:JSON.stringify({protocol:transferProtocol.value,loginName:transferLogin.value,sshPublicKey:transferProtocol.value==='sftp'?transferKey.value.trim():null,listenPort:transferProtocol.value==='ftp'?Number(transferPort.value):null,enabled:transferEnabled.value}),cache:'no-store'});if(!r.ok){const d=await r.json().catch(()=>null);throw Error(d?.code||'HTTP '+r.status);}}
    const r=await fetch(endpoint,{headers:authHeaders(),cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);transferAccess.value=await r.json();
   }catch(e){transferError.value=explain(e,lang.value);}finally{transferBusy.value=false;}
  }
  function siteHostname(siteId){return (websiteCatalog.value||[]).find(w=>w.siteId===siteId)?.hostname||'';}
  async function saveTransferProfile(payload){
   if(!serviceSite.value||transferBusy.value)return;transferBusy.value=true;transferError.value='';
   try{
    const endpoint=serviceBase()+'/transfer-access';
    const r=await fetch(endpoint,{method:'PUT',headers:{...authHeaders(),'Content-Type':'application/json'},body:JSON.stringify(payload),cache:'no-store'});
    if(!r.ok){const d=await r.json().catch(()=>null);throw Error(d?.code||'HTTP '+r.status);}
    const l=await fetch(endpoint,{headers:authHeaders(),cache:'no-store'});if(!l.ok)throw Error('HTTP '+l.status);transferAccess.value=await l.json();
   }catch(e){transferError.value=explain(e,lang.value);}finally{transferBusy.value=false;}
  }
  async function disableTransferProfiles(rows){
   if(!serviceSite.value||transferBusy.value)return;transferBusy.value=true;transferError.value='';
   try{
    const endpoint=serviceBase()+'/transfer-access';
    for(const row of rows){
     const r=await fetch(endpoint,{method:'PUT',headers:{...authHeaders(),'Content-Type':'application/json'},body:JSON.stringify(disablePayload(row)),cache:'no-store'});
     if(!r.ok){const d=await r.json().catch(()=>null);throw Error(d?.code||'HTTP '+r.status);}
    }
   }catch(e){transferError.value=explain(e,lang.value);}
   try{const l=await fetch(serviceBase()+'/transfer-access',{headers:authHeaders(),cache:'no-store'});if(l.ok)transferAccess.value=await l.json();}catch{}
   transferBusy.value=false;
  }
  async function activateFtp(access){
   transferProtocol.value='ftp';transferLogin.value=access.loginName;transferPort.value=access.listenPort;transferEnabled.value=true;
   await transferRequest(true);
  }
  async function revealFtpCredential(access){
   if(!serviceSite.value||transferBusy.value)return;transferBusy.value=true;transferError.value='';transferCredential.value='';
   try{
    const r=await fetch(serviceBase()+'/transfer-access/'+encodeURIComponent(access.accessId)+'/credential/reveal',{method:'POST',headers:authHeaders(),cache:'no-store'});
    if(!r.ok){const d=await r.json().catch(()=>null);throw Error(d?.code||'HTTP '+r.status);}
    const data=await r.json();transferCredential.value=data.password||'';
   }catch(e){transferError.value=explain(e,lang.value);}finally{transferBusy.value=false;}
  }
  async function ftpReload(){const l=await fetch(serviceBase()+'/transfer-access',{headers:authHeaders(),cache:'no-store'});if(!l.ok)throw Error('HTTP '+l.status);transferAccess.value=await l.json();}
  async function ftpSend(method,path,body){
   const r=await fetch(serviceBase()+path,{method,headers:{...authHeaders(),'Content-Type':'application/json'},body:body===undefined?undefined:JSON.stringify(body),cache:'no-store'});
   if(!r.ok){const d=await r.json().catch(()=>null);throw Error(d?.code||'HTTP '+r.status);}
   return r.status===204?null:await r.json().catch(()=>null);
  }
  async function ftpRun(work,notice){
   if(!serviceSite.value||transferBusy.value)return;transferBusy.value=true;transferError.value='';ftpNotice.value='';
   try{await work();if(notice)ftpNotice.value=notice;}catch(e){transferError.value=explain(e,lang.value);}
   try{await ftpReload();}catch{}
   transferBusy.value=false;
  }
  function ftpCreate(payload){const vi=lang.value==='vi';return ftpRun(()=>ftpSend('POST','/ftp-accounts',payload),vi?'Đã tạo tài khoản. Mật khẩu sẽ sẵn sàng sau khi máy chủ áp dụng; bấm “Xem mật khẩu một lần” khi hiện.':'Account created. The password is ready once the server applies it; use “Reveal password once” when it appears.');}
  function ftpUpdate(id,payload){return ftpRun(()=>ftpSend('PATCH','/ftp-accounts/'+encodeURIComponent(id),payload),lang.value==='vi'?'Đã lưu thay đổi.':'Changes saved.');}
  function ftpBulk(action,rows){
   const vi=lang.value==='vi';
   return ftpRun(async()=>{
    const ftp=rows.filter(r=>r.protocol==='ftp').map(r=>r.accessId),sftp=rows.filter(r=>r.protocol==='sftp');
    if(ftp.length)await ftpSend('POST','/ftp-accounts/bulk',{action,accessIds:ftp});
    // SFTP is a single profile with its own key: it can only be turned off here.
    if(sftp.length&&(action==='remove'||action==='disable'))for(const row of sftp)await ftpSend('PUT','/transfer-access',disablePayload(row));
   },action==='resetPassword'||action==='enable'?(vi?'Đã gửi yêu cầu. Mật khẩu mới sẽ hiện sau khi máy chủ áp dụng.':'Request sent. The new password appears once the server applies it.'):(vi?'Đã gửi yêu cầu cho máy chủ.':'Request sent to the server.'));
  }
  async function switchFtpSite(siteId){
   if(!siteId||siteId===serviceSite.value||transferBusy.value)return;
   serviceSite.value=siteId;transferAccess.value=[];transferCredential.value='';ftpNotice.value='';transferError.value='';
   await transferRequest(false);
  }
  const ftpSites=computed(()=>{const cur=(websiteCatalog.value||[]).find(w=>w.siteId===serviceSite.value);if(!cur)return [];return (websiteCatalog.value||[]).filter(w=>!w.deprovisionedUtc&&(cur.subscriptionId?w.subscriptionId===cur.subscriptionId:w.siteId===cur.siteId));});
  async function ruleRequest(save=false){
   if(!serviceSite.value||ruleBusy.value)return;ruleBusy.value=true;ruleError.value='';
   try{
    const endpoint=serviceBase()+'/http-rules';
    if(save){const r=await fetch(endpoint,{method:'POST',headers:{...authHeaders(),'Content-Type':'application/json'},body:JSON.stringify({kind:ruleKind.value,sourcePath:ruleSource.value,targetValue:ruleTarget.value,statusCode:Number(ruleStatus.value)}),cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);}
    const r=await fetch(endpoint,{headers:authHeaders(),cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);httpRules.value=await r.json();
   }catch(e){ruleError.value=explain(e,lang.value);}finally{ruleBusy.value=false;}
  }
  async function taskRequest(save=false){
   if(!serviceSite.value||taskBusy.value)return;taskBusy.value=true;taskError.value='';
   try{
    const endpoint=serviceBase()+'/scheduled-tasks';
    if(save){const r=await fetch(endpoint,{method:'POST',headers:{...authHeaders(),'Content-Type':'application/json'},body:JSON.stringify({name:taskName.value,actionKind:taskActionKind.value,actionValue:taskActionValue.value,scheduleKind:taskScheduleKind.value,scheduleValue:taskScheduleValue.value,enabled:taskEnabled.value}),cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);taskName.value='';}
    const r=await fetch(endpoint,{headers:authHeaders(),cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);scheduledTasks.value=await r.json();
   }catch(e){taskError.value=explain(e,lang.value);}finally{taskBusy.value=false;}
  }
  async function backupRequest(save=false){
   if(!backupSite.value||backupBusy.value)return;backupBusy.value=true;backupError.value='';
   const base='/api/v1/tenants/'+encodeURIComponent(tenant.value)+'/websites/'+encodeURIComponent(backupSite.value)+'/backups';
   try{
    if(save){
     const r=await fetch(base,{method:'POST',headers:{...authHeaders(),'Content-Type':'application/json'},body:JSON.stringify({scope:backupScope.value,retentionDays:Number(backupRetentionDays.value)}),cache:'no-store'});
     if(!r.ok)throw Error('HTTP '+r.status);
    }
    const r=await fetch(base,{headers:authHeaders(),cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);backupList.value=await r.json();
   }catch(e){backupError.value=explain(e,lang.value);}finally{backupBusy.value=false;}
  }
  async function loadBackupItems(backup){
   if(!backupSite.value||backupBusy.value)return;backupBusy.value=true;backupError.value='';backupSelected.value=backup.backupId;backupItems.value=[];restoreConfirm.value=false;
   try{
    const r=await fetch('/api/v1/tenants/'+encodeURIComponent(tenant.value)+'/websites/'+encodeURIComponent(backupSite.value)+'/backups/'+encodeURIComponent(backup.backupId)+'/items',{headers:authHeaders(),cache:'no-store'});
    if(!r.ok)throw Error('HTTP '+r.status);backupItems.value=await r.json();
   }catch(e){backupError.value=explain(e,lang.value);}finally{backupBusy.value=false;}
  }
  async function restoreBackup(backup){
   if(!backupSite.value||backupBusy.value||!restoreConfirm.value)return;backupBusy.value=true;backupError.value='';
   try{
    const r=await fetch('/api/v1/tenants/'+encodeURIComponent(tenant.value)+'/websites/'+encodeURIComponent(backupSite.value)+'/backups/'+encodeURIComponent(backup.backupId)+'/restore',{method:'POST',headers:{...authHeaders(),'Content-Type':'application/json'},body:JSON.stringify({confirm:true}),cache:'no-store'});
    if(!r.ok){const d=await r.json().catch(()=>null);throw Error(d?.code||'HTTP '+r.status);}
    restoreConfirm.value=false;
   }catch(e){backupError.value=explain(e,lang.value);}finally{backupBusy.value=false;await backupRequest(false);}
  }
  async function loadBackupFeatures(){
   try{const r=await fetch('/api/v1/backup/features',{headers:authHeaders(),cache:'no-store'});backupManage.value=r.ok&&(await r.json()).manage===true;}catch{backupManage.value=false;}
  }
  async function deleteBackup(backup){
   if(!backupSite.value||backupBusy.value||!backupDeleteConfirm.value||!canDelete(backup,backupManage.value))return;backupBusy.value=true;backupError.value='';
   try{
    const r=await fetch('/api/v1/tenants/'+encodeURIComponent(tenant.value)+'/websites/'+encodeURIComponent(backupSite.value)+'/backups/'+encodeURIComponent(backup.backupId)+'/delete',{method:'POST',headers:{...authHeaders(),'Content-Type':'application/json'},body:JSON.stringify({confirm:true}),cache:'no-store'});
    if(!r.ok){const d=await r.json().catch(()=>null);throw Error(d?.code||'HTTP '+r.status);}
    backupDeleteConfirm.value=false;backupSelected.value='';backupItems.value=[];
   }catch(e){backupError.value=explain(e,lang.value);}finally{backupBusy.value=false;await backupRequest(false);}
  }
  async function backupSubscriptionRequest(){
   if(!backupSubscription.value||backupBusy.value||!backupManage.value)return;backupBusy.value=true;backupError.value='';backupSubResult.value=[];
   try{
    const r=await fetch('/api/v1/tenants/'+encodeURIComponent(tenant.value)+'/subscriptions/'+encodeURIComponent(backupSubscription.value)+'/backups',{method:'POST',headers:{...authHeaders(),'Content-Type':'application/json'},body:JSON.stringify({scope:backupScope.value,retentionDays:Number(backupRetentionDays.value)}),cache:'no-store'});
    if(!r.ok)throw Error('HTTP '+r.status);backupSubResult.value=await r.json();
   }catch(e){backupError.value=explain(e,lang.value);}finally{backupBusy.value=false;if(backupSite.value)await backupRequest(false);}
  }
  async function backupScheduleRequest(save=false){
   if(!backupSite.value||backupBusy.value)return;backupBusy.value=true;backupError.value='';
   const endpoint='/api/v1/tenants/'+encodeURIComponent(tenant.value)+'/websites/'+encodeURIComponent(backupSite.value)+'/backup-schedule';
   try{
    if(save){
     const r=await fetch(endpoint,{method:'PUT',headers:{...authHeaders(),'Content-Type':'application/json'},body:JSON.stringify({scope:backupScheduleScope.value,cadence:backupCadence.value,dayOfWeek:backupCadence.value==='weekly'?Number(backupDayOfWeek.value):null,timeUtc:backupTimeUtc.value,retentionDays:Number(backupScheduleRetention.value),enabled:backupScheduleEnabled.value}),cache:'no-store'});
     if(!r.ok)throw Error('HTTP '+r.status);
    }
    const r=await fetch(endpoint,{headers:authHeaders(),cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);const d=await r.json();
    backupScheduleEnabled.value=!!d.enabled;backupScheduleScope.value=d.scope||'full';backupCadence.value=d.cadence||'daily';backupDayOfWeek.value=d.dayOfWeek??1;backupTimeUtc.value=d.timeUtc||'02:00';backupScheduleRetention.value=d.retentionDays||7;backupNextRunUtc.value=d.nextRunUtc||null;
   }catch(e){backupError.value=explain(e,lang.value);}finally{backupBusy.value=false;}
  }
  async function backupExportRequest(backup){
   if(backupBusy.value)return;backupSelected.value=backup.backupId;backupBusy.value=true;backupError.value='';backupExports.value=[];
   try{
    const base='/api/v1/tenants/'+encodeURIComponent(tenant.value)+'/websites/'+encodeURIComponent(backupSite.value)+'/backups/'+encodeURIComponent(backup.backupId)+'/exports';
    const r=await fetch(base,{method:'POST',headers:authHeaders(),cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);
    const list=await fetch(base,{headers:authHeaders(),cache:'no-store'});if(list.ok)backupExports.value=await list.json();
   }catch(e){backupError.value=explain(e,lang.value);}finally{backupBusy.value=false;}
  }
  async function loadBackupExports(backup){
   if(backupBusy.value)return;backupBusy.value=true;backupError.value='';backupSelected.value=backup.backupId;
   try{const r=await fetch('/api/v1/tenants/'+encodeURIComponent(tenant.value)+'/websites/'+encodeURIComponent(backupSite.value)+'/backups/'+encodeURIComponent(backup.backupId)+'/exports',{headers:authHeaders(),cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);backupExports.value=await r.json();}catch(e){backupError.value=explain(e,lang.value);}finally{backupBusy.value=false;}
  }
  async function downloadBackupExport(backup,entry){
   if(backupBusy.value)return;backupBusy.value=true;backupError.value='';
   try{
    const base='/api/v1/tenants/'+encodeURIComponent(tenant.value)+'/websites/'+encodeURIComponent(backupSite.value)+'/backups/'+encodeURIComponent(backup.backupId)+'/exports/'+encodeURIComponent(entry.exportId);
    const r=await fetch(base+'/download-ticket',{method:'POST',headers:authHeaders(),cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);
    const d=await r.json();if(!d.ticket)throw Error('Missing download ticket');
    const a=document.createElement('a');a.href=base+'/download?ticket='+encodeURIComponent(d.ticket);a.download='esc-backup-'+backup.backupId+'.escbackup.zip';document.body.appendChild(a);a.click();a.remove();
   }catch(e){backupError.value=explain(e,lang.value);}finally{backupBusy.value=false;}
  }
  async function backupStorageAdmin(serverId,save=false){
   if(principal.value?.role!=='Admin'||backupStorageBusy.value)return;backupStorageServer.value=serverId;backupStorageBusy.value=true;backupStorageError.value='';
   const endpoint='/api/v1/admin/servers/'+encodeURIComponent(serverId)+'/backup-storage';
   try{
    if(save){
     const r=await fetch(endpoint,{method:'PUT',headers:{...authHeaders(),'Content-Type':'application/json'},body:JSON.stringify({provider:backupStorageProvider.value,endpoint:backupStorageProvider.value==='s3'?backupStorageEndpoint.value.trim()||null:null,region:backupStorageProvider.value==='s3'?backupStorageRegion.value.trim()||null:null,bucket:backupStorageProvider.value==='s3'?backupStorageBucket.value.trim()||null:null,prefix:backupStoragePrefix.value.trim(),enabled:backupStorageEnabled.value}),cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);
    }
    const r=await fetch(endpoint,{headers:authHeaders(),cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);const d=await r.json();backupStorageProvider.value=d.provider||'local';backupStorageEndpoint.value=d.endpoint||'';backupStorageRegion.value=d.region||'';backupStorageBucket.value=d.bucket||'';backupStoragePrefix.value=d.prefix||'esc-hosting';backupStorageEnabled.value=!!d.enabled;
   }catch(e){backupStorageError.value=explain(e,lang.value);}finally{backupStorageBusy.value=false;}
  }
  async function databaseRequest(save=false){
   if(!databaseSite.value||databaseBusy.value)return;databaseBusy.value=true;databaseError.value='';databaseCredential.value='';
   const base='/api/v1/tenants/'+encodeURIComponent(tenant.value)+'/websites/'+encodeURIComponent(databaseSite.value);
   try{
    if(save){
     const r=await fetch(base+'/databases',{method:'POST',headers:{...authHeaders(),'Content-Type':'application/json'},body:JSON.stringify({engine:databaseEngine.value,quotaMb:Number(databaseQuotaMb.value)}),cache:'no-store'});
     if(!r.ok){const d=await r.json().catch(()=>null);throw Error(d?.code||'HTTP '+r.status);}
    }
    const [engines,databases]=await Promise.all(['/database-engines','/databases'].map(p=>fetch(base+p,{headers:authHeaders(),cache:'no-store'})));
    if(!engines.ok||!databases.ok)throw Error('HTTP '+(!engines.ok?engines.status:databases.status));
    databaseEngines.value=await engines.json();databaseList.value=await databases.json();
    if(!databaseEngines.value.some(e=>e.enabled&&e.engine===databaseEngine.value)){const first=databaseEngines.value.find(e=>e.enabled);databaseEngine.value=first?.engine||'sqlserver';}
   }catch(e){databaseError.value=explain(e,lang.value);}finally{databaseBusy.value=false;}
  }
  async function revealDatabaseCredential(database){
   if(databaseBusy.value)return;databaseBusy.value=true;databaseError.value='';databaseCredential.value='';
   try{
    const r=await fetch('/api/v1/tenants/'+encodeURIComponent(tenant.value)+'/websites/'+encodeURIComponent(databaseSite.value)+'/databases/'+encodeURIComponent(database.databaseId)+'/credential/reveal',{method:'POST',headers:authHeaders(),cache:'no-store'});
    if(!r.ok)throw Error('HTTP '+r.status);const d=await r.json();databaseCredential.value=d.password||'';
   }catch(e){databaseError.value=explain(e,lang.value);}finally{databaseBusy.value=false;}
  }
  async function databaseEngineAdmin(serverId,save=false,capability=null){
   if(principal.value?.role!=='Admin'||databaseAdminBusy.value)return;if(!save){serverDatabaseEngines.value=[];newDatabaseVersion.value='';}databaseServer.value=serverId;databaseAdminBusy.value=true;databaseAdminError.value='';
   const endpoint='/api/v1/admin/servers/'+encodeURIComponent(serverId)+'/database-engines';
   try{
    if(save){
     const engine=capability?.engine||newDatabaseEngine.value,version=capability?.version||newDatabaseVersion.value.trim(),enabled=capability?!capability.enabled:true;
     const r=await fetch(endpoint,{method:'PUT',headers:{...authHeaders(),'Content-Type':'application/json'},body:JSON.stringify({engine,version,enabled}),cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);
     if(!capability)newDatabaseVersion.value='';
    }
    const r=await fetch(endpoint,{headers:authHeaders(),cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);serverDatabaseEngines.value=await r.json();
   }catch(e){databaseAdminError.value=explain(e,lang.value);serverDatabaseEngines.value=[];}finally{databaseAdminBusy.value=false;}
  }
  async function deleteDatabaseEngine(serverId,engine){
   if(databaseAdminBusy.value||!window.confirm(lang.value==='vi'?'Xóa cấu hình database server đã thêm nhầm?':'Delete this unused database server configuration?'))return;
   databaseAdminBusy.value=true;databaseAdminError.value='';
   try{
    const endpoint='/api/v1/admin/servers/'+encodeURIComponent(serverId)+'/database-engines';
    const r=await fetch(endpoint+'/'+encodeURIComponent(engine),{method:'DELETE',headers:authHeaders(),cache:'no-store'});
    if(!r.ok){const d=await r.json().catch(()=>null);throw Error(d?.code||'HTTP '+r.status);}
    const list=await fetch(endpoint,{headers:authHeaders(),cache:'no-store'});if(!list.ok)throw Error('HTTP '+list.status);serverDatabaseEngines.value=await list.json();
   }catch(e){databaseAdminError.value=explain(e,lang.value);}finally{databaseAdminBusy.value=false;}
  }

  async function githubRequest(action='load'){
   if(!tenant.value||!githubSite.value||githubBusy.value)return;githubBusy.value=true;githubError.value='';
   const base='/api/v1/tenants/'+encodeURIComponent(tenant.value)+'/websites/'+encodeURIComponent(githubSite.value)+'/github-deployment';
   try{
    if(action==='save'){
     const r=await fetch(base,{method:'PUT',headers:{...authHeaders(),'Content-Type':'application/json'},body:JSON.stringify({owner:githubOwner.value.trim(),repository:githubRepo.value.trim(),branch:githubBranch.value.trim(),enabled:githubEnabled.value,rotateTrigger:githubRotateTrigger.value}),cache:'no-store'});
     if(!r.ok)throw Error('HTTP '+r.status);const d=await r.json();githubTriggerToken.value=d.triggerToken||'';githubRotateTrigger.value=false;
    }else if(action==='deploy'){
     const r=await fetch(base+'/jobs',{method:'POST',headers:{...authHeaders(),'Content-Type':'application/json','Idempotency-Key':crypto.randomUUID()},body:JSON.stringify({commitSha:githubCommit.value.trim()||null}),cache:'no-store'});
     if(!r.ok){const d=await r.json().catch(()=>null);throw Error(d?.code||'HTTP '+r.status);}githubCommit.value='';
    }else if(action?.startsWith('retry:')){
     const jobId=action.slice(6);
     const r=await fetch(base+'/jobs/'+encodeURIComponent(jobId)+'/retry',{method:'POST',headers:authHeaders(),cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);
    }
    const r=await fetch(base,{headers:authHeaders(),cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);githubView.value=await r.json();
    if(githubView.value?.config){const x=githubView.value.config;githubOwner.value=x.repoOwner;githubRepo.value=x.repoName;githubBranch.value=x.branchName;githubEnabled.value=x.enabled;}
   }catch(e){githubError.value=explain(e,lang.value);}finally{githubBusy.value=false;}
  }
  async function migrationLoadSource(){
   if(!migrationSourceTenant.value||migrationBusy.value)return;migrationBusy.value=true;migrationError.value='';
   try{
    const base='/api/v1/tenants/'+encodeURIComponent(migrationSourceTenant.value);
    const sites=await fetch(base+'/websites',{headers:authHeaders(),cache:'no-store'});if(!sites.ok)throw Error('HTTP '+sites.status);
    migrationSourceWebsites.value=await sites.json();
    if(migrationSourceSite.value){
     const backups=await fetch(base+'/websites/'+encodeURIComponent(migrationSourceSite.value)+'/backups',{headers:authHeaders(),cache:'no-store'});if(!backups.ok)throw Error('HTTP '+backups.status);
     migrationSourceBackups.value=(await backups.json()).filter(b=>b.state==='ready');
    }else migrationSourceBackups.value=[];
   }catch(e){migrationError.value=explain(e,lang.value);migrationSourceWebsites.value=[];migrationSourceBackups.value=[];}finally{migrationBusy.value=false;}
  }
  async function migrationLoadTarget(){
   if(!migrationTargetTenant.value||migrationBusy.value)return;migrationBusy.value=true;migrationError.value='';
   try{
    const base='/api/v1/tenants/'+encodeURIComponent(migrationTargetTenant.value);
    const [subs,servers]=await Promise.all([fetch(base+'/subscriptions',{headers:authHeaders(),cache:'no-store'}),fetch(base+'/website-servers',{headers:authHeaders(),cache:'no-store'})]);
    if(!subs.ok||!servers.ok)throw Error('HTTP '+(!subs.ok?subs.status:servers.status));
    migrationTargetSubscriptions.value=(await subs.json()).filter(s=>s.status==='active'&&s.quotaState==='normal');
    migrationTargetServers.value=(await servers.json()).filter(s=>s.enabled);
   }catch(e){migrationError.value=explain(e,lang.value);migrationTargetSubscriptions.value=[];migrationTargetServers.value=[];}finally{migrationBusy.value=false;}
  }
  async function migrationRequest(action='list',migrationId=null){
   if(migrationBusy.value)return;migrationBusy.value=true;migrationError.value='';
   try{
    if(action==='verify'||action==='rollback'){
     let note=null;
     if(action==='verify'){note=window.prompt(lang.value==='vi'?'Ghi kết quả kiểm tra ứng dụng tại website staging (tối thiểu 10 ký tự):':'Record application checks on the staging website (at least 10 characters):');if(!note)return;}
     if(action==='rollback'&&!window.confirm(lang.value==='vi'?'Dừng website đích và giữ nguyên website nguồn, dữ liệu và DNS?':'Stop the target and preserve source hosting, data and DNS?'))return;
     const r=await fetch('/api/v1/admin/migrations/'+encodeURIComponent(migrationId)+'/'+action,{method:'POST',headers:{...authHeaders(),'Content-Type':'application/json'},body:action==='verify'?JSON.stringify({note}):undefined,cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);
    }else if(action==='create'){
     const r=await fetch('/api/v1/admin/migrations' ,{method:'POST',headers:{...authHeaders(),'Content-Type':'application/json'},body:JSON.stringify({sourceTenantId:migrationSourceTenant.value,sourceSiteId:migrationSourceSite.value,sourceBackupId:migrationSourceBackup.value,targetSubscriptionId:migrationTargetSubscription.value,targetServerId:migrationTargetServer.value,targetSiteName:migrationSiteName.value.trim(),targetHostname:migrationHostname.value.trim(),targetPort:Number(migrationPort.value)}),cache:'no-store'});
     if(!r.ok){const d=await r.json().catch(()=>null);throw Error(d?.code||'HTTP '+r.status);}
    }else if(action==='advance'){
     const r=await fetch('/api/v1/admin/migrations/advance',{method:'POST',headers:authHeaders(),cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);
    }
    const r=await fetch('/api/v1/admin/migrations',{headers:authHeaders(),cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);migrations.value=await r.json();
   }catch(e){migrationError.value=explain(e,lang.value);}finally{migrationBusy.value=false;}
  }
  async function partnerClientRequest(action='list',client=null){
   if(principal.value?.role!=='Admin'||partnerBusy.value)return;partnerBusy.value=true;partnerError.value='';
   try{
    if(action==='create'){
     partnerSecret.value='';
     const scopes=[];if(partnerRead.value)scopes.push('hosting.read');if(partnerWrite.value)scopes.push('hosting.write');
     const r=await fetch('/api/v1/admin/partner-clients',{method:'POST',headers:{...authHeaders(),'Content-Type':'application/json'},body:JSON.stringify({tenantId:partnerTenant.value,name:partnerName.value.trim(),scopes,expiresUtc:null}),cache:'no-store'});
     if(!r.ok)throw Error('HTTP '+r.status);const d=await r.json();partnerSecret.value=d.apiKey||'';partnerName.value='';
    }else if(action==='toggle'&&client){
     const r=await fetch('/api/v1/admin/partner-clients/'+encodeURIComponent(client.clientId)+'/enabled',{method:'PUT',headers:{...authHeaders(),'Content-Type':'application/json'},body:JSON.stringify({enabled:!client.enabled}),cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);
    }
    const q=partnerTenant.value?'?tenantId='+encodeURIComponent(partnerTenant.value):'';
    const r=await fetch('/api/v1/admin/partner-clients'+q,{headers:authHeaders(),cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);partnerClients.value=await r.json();
   }catch(e){partnerError.value=explain(e,lang.value);}finally{partnerBusy.value=false;}
  }
  async function memberMappingRequest(save=false,mapping=null){
   if(principal.value?.role!=='Admin'||memberMappingBusy.value)return;memberMappingBusy.value=true;memberMappingError.value='';
   try{
    if(save){
     const product=mapping?.productId||memberProductId.value.trim(),plan=mapping?.planId||memberPlanId.value,enabled=mapping?!mapping.enabled:memberMappingEnabled.value;
     const r=await fetch('/api/v1/admin/integrations/member/products',{method:'PUT',headers:{...authHeaders(),'Content-Type':'application/json'},body:JSON.stringify({productId:product,planId:plan,enabled}),cache:'no-store'});
     if(!r.ok)throw Error('HTTP '+r.status);
     if(!mapping){memberProductId.value='';memberPlanId.value='';memberMappingEnabled.value=true;}
    }
    const r=await fetch('/api/v1/admin/integrations/member/products',{headers:authHeaders(),cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);memberMappings.value=await r.json();
   }catch(e){memberMappingError.value=explain(e,lang.value);}finally{memberMappingBusy.value=false;}
  }
  async function planRequest(save=false,id=null){
   if(principal.value?.role!=='Admin'||planBusy.value)return;planBusy.value=true;planError.value='';
   let saved=false;
   try{
    if(save){
     const endpoint=id?'/api/v1/admin/service-plans/'+encodeURIComponent(id):'/api/v1/admin/service-plans';
     const r=await fetch(endpoint,{method:id?'PUT':'POST',headers:{...authHeaders(),'Content-Type':'application/json'},body:JSON.stringify(save),cache:'no-store'});
     if(!r.ok){const d=await r.json().catch(()=>null);throw Error(d?.code||'HTTP '+r.status);}
     saved=true;
    }
    const r=await fetch('/api/v1/admin/service-plans',{headers:authHeaders(),cache:'no-store'});if(!r.ok)throw Error('HTTP '+r.status);servicePlans.value=await r.json();
   }catch(e){planError.value=explain(e,lang.value);}finally{planBusy.value=false;}
   return saved;
  }
  async function loadWebsites() {
   if(!token.value || !tenant.value || websiteBusy.value) return;
   const generation=++websiteGeneration, requestedTenant=tenant.value, requestedToken=token.value;
   const current=()=>generation===websiteGeneration && requestedTenant===tenant.value && requestedToken===token.value;
   websiteBusy.value=true; websiteError.value='';
   const base='/api/v1/tenants/'+encodeURIComponent(requestedTenant);
   try {
    const [sites,servers,subs]=await Promise.all(['/websites','/website-servers','/subscriptions'].map(p=>fetch(base+p,{headers:{Authorization:'Bearer '+requestedToken},cache:'no-store'})));
    if(!sites.ok||!servers.ok||!subs.ok) throw Error('HTTP '+(!sites.ok?sites.status:!servers.ok?servers.status:subs.status));
    const [catalog,available,subscriptionList]=await Promise.all([sites.json(),servers.json(),subs.json()]);
    if(current()) {websiteCatalog.value=catalog; websiteServers.value=available; subscriptions.value=subscriptionList; if(!subscriptionList.some(s=>s.status==='active'&&s.subscriptionId===selectedSubscription.value))selectedSubscription.value=subscriptionList.find(s=>s.status==='active')?.subscriptionId||''; const bound=subscriptionList.find(s=>s.subscriptionId===selectedSubscription.value)?.serverId; server.value=bound||chooseServer(available,server.value)||available.find(s=>s.enabled)?.serverId||'';}
   } catch(e) {if(current()) {websiteError.value=explain(e,lang.value);websiteCatalog.value=null;websiteServers.value=[];}}
   finally {if(current())websiteBusy.value=false;}
  }
  async function loadJobs() {
   result.value=''; jobs.value=null;
   const generation=++jobsGeneration, requestedTenant=tenant.value, requestedToken=token.value;
   try {
    const r=await fetch('/api/v1/tenants/'+encodeURIComponent(requestedTenant)+'/jobs',{headers:authHeaders()});
    if(!r.ok)throw Error('HTTP '+r.status);
    const data=await r.json();
    if(generation===jobsGeneration && tenant.value===requestedTenant && token.value===requestedToken) jobs.value=data;
   } catch(e){ if(generation===jobsGeneration && token.value===requestedToken){jobs.value=null;result.value=explain(e,lang.value);} }
  }
  async function loadServerMetrics() {
   result.value=''; serverMetrics.value=null;
   const generation=++metricsGeneration, requestedTenant=tenant.value, requestedServer=server.value, requestedToken=token.value;
   try {
    const r=await fetch('/api/v1/tenants/'+encodeURIComponent(requestedTenant)+'/servers/'+encodeURIComponent(requestedServer)+'/metrics',{headers:authHeaders()});
    if(!r.ok)throw Error('HTTP '+r.status);
    const data=await r.json();
    if(generation===metricsGeneration && tenant.value===requestedTenant && server.value===requestedServer && token.value===requestedToken) serverMetrics.value=data;
   } catch(e){ if(generation===metricsGeneration && token.value===requestedToken) result.value=explain(e,lang.value); }
  }
  watch([page,token],()=>{if(page.value==='backup'&&token.value)loadBackupFeatures();else if(!token.value)backupManage.value=false;},{immediate:true});
  watch(selectedSubscription, id=>{const bound=subscriptions.value.find(s=>s.subscriptionId===id)?.serverId;if(bound)server.value=bound;});
  async function enqueue() {
   result.value='';
   const generation=++resultGeneration, requestedTenant=tenant.value, requestedToken=token.value;
   try {
    idempotencyKey ||= crypto.randomUUID();
    const r=await fetch('/api/v1/tenants/'+encodeURIComponent(tenant.value)+'/websites',{method:'POST',headers:{...authHeaders(),'Content-Type':'application/json','Idempotency-Key':idempotencyKey},body:JSON.stringify({serverId:server.value,platform:platform.value,name:name.value,hostname:hostname.value,port:Number(port.value),subscriptionId:selectedSubscription.value||null})});
    if(!r.ok){const d=await r.json().catch(()=>null);throw Error(d?.code||'HTTP '+r.status);}
    const data=await r.json();
    if(generation===resultGeneration && tenant.value===requestedTenant && token.value===requestedToken) {result.value=(lang.value==='vi'?'Máy chủ đã nhận yêu cầu. Theo dõi tiến độ trong Lịch sử tác vụ.':'Request received. Check Job history for progress.')+(data.jobId?' · '+data.jobId:''); await loadWebsites();}
   } catch(e){if(generation===resultGeneration && tenant.value===requestedTenant && token.value===requestedToken) result.value=explain(e,lang.value);}
  }
  // Scoped automatic reads use their own abort signal and never invoke mutation functions.
  const siteModules={
   backup:{site:backupSite,busy:backupBusy,error:backupError,clear:()=>{backupList.value=[];backupItems.value=[];backupExports.value=[];backupSelected.value='';restoreConfirm.value=false;},paths:['/backups'],apply:([items])=>{backupList.value=items;}},
   databases:{site:databaseSite,busy:databaseBusy,error:databaseError,clear:()=>{databaseList.value=[];databaseEngines.value=[];databaseCredential.value='';},paths:['/database-engines','/databases'],apply:([engines,items])=>{databaseEngines.value=engines;databaseList.value=items;if(!engines.some(e=>e.enabled&&e.engine===databaseEngine.value))databaseEngine.value=engines.find(e=>e.enabled)?.engine||'sqlserver';}},
   files:{site:serviceSite,busy:fileBusy,error:fileError,clear:()=>{fileOps.value=[];fileResultText.value='';},paths:['/files'],apply:([items])=>{fileOps.value=items;}},
   transfer:{site:serviceSite,busy:transferBusy,error:transferError,clear:()=>{transferAccess.value=[];transferCredential.value='';},paths:['/transfer-access'],apply:([items])=>{transferAccess.value=items;}},
   redirects:{site:serviceSite,busy:ruleBusy,error:ruleError,clear:()=>{httpRules.value=[];},paths:['/http-rules'],apply:([items])=>{httpRules.value=items;}},
   scheduled:{site:serviceSite,busy:taskBusy,error:taskError,clear:()=>{scheduledTasks.value=[];},paths:['/scheduled-tasks'],apply:([items])=>{scheduledTasks.value=items;}},
   github:{site:githubSite,busy:githubBusy,error:githubError,clear:()=>{githubView.value=null;githubTriggerToken.value='';githubOwner.value='';githubRepo.value='';githubCommit.value='';githubRotateTrigger.value=false;},paths:['/github-deployment'],apply:([view])=>{githubView.value=view;if(view?.config){githubOwner.value=view.config.repoOwner;githubRepo.value=view.config.repoName;githubBranch.value=view.config.branchName;githubEnabled.value=view.config.enabled;}}}
  };
  const adminLists={
   plans:[{busy:planBusy,error:planError,path:'/api/v1/admin/service-plans',target:servicePlans},{busy:memberMappingBusy,error:memberMappingError,path:'/api/v1/admin/integrations/member/products',target:memberMappings}],
   migrations:[{busy:migrationBusy,error:migrationError,path:'/api/v1/admin/migrations',target:migrations}],
   tools:[{busy:partnerBusy,error:partnerError,path:'/api/v1/admin/partner-clients',target:partnerClients}]
  };
  watch([page,token,tenant,websiteCatalog,backupSite,databaseSite,serviceSite,githubSite],(_,__,onCleanup)=>{
   const m=siteModules[page.value], session=token.value, selectedTenantValue=tenant.value;
   if(!m||!session||signInOnly.value||!selectedTenantValue||!Array.isArray(websiteCatalog.value))return;
   if(!websiteCatalog.value.some(w=>w.siteId===m.site.value)){
    m.clear();if(m.site.value)m.site.value='';return;
   }
   if(m.busy.value)return;
   const selectedSite=m.site.value, controller=new AbortController(), signal=controller.signal;
   m.clear();m.error.value='';m.busy.value=true;let active=true;
   const current=()=>!signal.aborted&&session===token.value&&selectedTenantValue===tenant.value&&selectedSite===m.site.value;
   onCleanup(()=>{controller.abort();if(active){active=false;m.busy.value=false;}});
   const base='/api/v1/tenants/'+encodeURIComponent(selectedTenantValue)+'/websites/'+encodeURIComponent(selectedSite);
   Promise.all(m.paths.map(async p=>{const r=await fetch(base+p,{headers:{Authorization:'Bearer '+session},cache:'no-store',signal});if(!r.ok)throw Error('HTTP '+r.status);return r.json();}))
    .then(data=>{if(current())m.apply(data);}).catch(e=>{if(current())m.error.value=explain(e,lang.value);}).finally(()=>{if(current()){active=false;m.busy.value=false;}});
  });
  watch([page,token],(_,__,onCleanup)=>{
   if(principal.value?.role!=='Admin'||signInOnly.value||!token.value)return;
   const targets=(adminLists[page.value]||[]).filter(t=>!t.busy.value), session=token.value;
   const controller=new AbortController(), signal=controller.signal;
   const active=new Set(targets);
   onCleanup(()=>{controller.abort();for(const t of active)t.busy.value=false;});
   for(const t of targets){
    t.busy.value=true;t.error.value='';t.target.value=[];
    const path=t.path+(t.target===partnerClients&&partnerTenant.value?'?tenantId='+encodeURIComponent(partnerTenant.value):'');
    fetch(path,{headers:{Authorization:'Bearer '+session},cache:'no-store',signal}).then(r=>{if(!r.ok)throw Error('HTTP '+r.status);return r.json();})
     .then(data=>{if(!signal.aborted&&token.value===session)t.target.value=data;}).catch(e=>{if(!signal.aborted&&token.value===session)t.error.value=explain(e,lang.value);})
     .finally(()=>{if(!signal.aborted&&token.value===session){active.delete(t);t.busy.value=false;}});
   }
  });
  // One selectable tenant is used automatically; the chooser only appears when there is a real choice.
  watch([principal,adminTenants,tenant],()=>{const next=autoTenant(principal.value,tenant.value,adminTenants.value);if(next)tenant.value=next;},{flush:'sync'});
  // Navigation auto-load never calls a mutation or accesses an unselected site.
  const reads={catalog:loadWebsites,jobs:loadJobs,accounts:()=>adminRequest(),tenants:()=>tenantRequest('list'),servers:()=>serverRequest('list'),audit:loadAudit,sessions:loadSessions};
  watch([page,tenant,token],([target,selectedTenantValue,session],_,onCleanup)=>{
   if(!session||!principal.value)return;
   if(principal.value.role==='Admin'&&needsTenantList(target,adminTenants.value.length>0))tenantRequest('list');
   const timer=setTimeout(()=>{for(const key of pageReads(target,principal.value?.role,!!selectedTenantValue,signInOnly.value))reads[key]?.();},200);
   onCleanup(()=>clearTimeout(timer));
  });
  function openSite(target,siteId){
   if(!Object.hasOwn(siteModules,target)||!tenant.value||!siteId||!token.value||signInOnly.value)return;
   const module=siteModules[target];
   if(module.busy.value)return;
   module.clear();
   websiteCatalog.value=null;
   module.site.value=siteId;
   navigate(target);
  }
  function siteAction(tool,id){
   if(tool==='domains')return domainRequest(id);
   if(tool==='ssl')return sslSettings(id);
   if(tool==='settings')return hostingSettings(id);

   openSite(tool,id);
  }
  return { custAdv, custAdvCount, emptyCustomerFilters, planExpiryWarnings, planExpiryText, expiryWarning, expiryWarningText, httpsRedirect, httpsRedirectBusy, httpsRedirectError, toggleHttpsRedirect, backupManage, backupSubscription, backupSubResult, backupDeleteConfirm, loadBackupFeatures, deleteBackup, backupSubscriptionRequest, canDelete, canRestore, isExpiring, originLabel, formatBytes, outcomeLabel, restoring, SERVER_VIEWS, custOwnBusy, custConvertError, confirmCustomerMove, confirmCustomerConvert, custMoveOpen, custMoveOwner, custMoveOwners, custMoveError, openCustomerMove, closeCustomerMove, custConvertOpen, custConvertPlans, openCustomerConvert, closeCustomerConvert, custSelectedRows, custStatusMenu, custStatusDialog, custStatusResults, custRemoveOpen, custRemoveConfirm, custLabel, chooseCustomerStatus, closeCustomerStatusDialog, confirmCustomerStatus, openCustomerRemove, closeCustomerRemove, custCanRemove, customerRemoveSupported, customerMoveSupported, customerConvertSupported, customerImpersonateSupported, customerProvider, siteHostname, saveTransferProfile, disableTransferProfiles, navCounts, sidebarGroups, custSel, custPageSize, custPageNo, custStatusBusy, custPages, pagedCustomers, custAllSelected, toggleAllCustomers, resetting, resetDone, usageAmount, remember, rememberedUntil, receipt, stateLabel, explain, listing, fileNotice, readPath, siteAction, openSite, icons, Bell, Search, ChevronDown, folded, version, signInOnly, mfaRequired, mfaDisabled, useMfa, navSearch, navigationMatches, helpText, websiteFirewallEnabled, firewallServer, retentionSite, retentionView, retentionPreflight, retentionBusy, retentionError, retentionRequest, githubSite, githubView, githubBusy, githubError, githubOwner, githubRepo, githubBranch, githubEnabled, githubRotateTrigger, githubTriggerToken, githubCommit, githubRequest, migrations, migrationBusy, migrationError, migrationSourceTenant, migrationSourceSite, migrationSourceBackup, migrationSourceWebsites, migrationSourceBackups, migrationTargetTenant, migrationTargetSubscription, migrationTargetServer, migrationTargetSubscriptions, migrationTargetServers, migrationSiteName, migrationHostname, migrationPort, migrationLoadSource, migrationLoadTarget, migrationRequest, partnerClients, partnerBusy, partnerError, partnerTenant, partnerName, partnerRead, partnerWrite, partnerSecret, partnerClientRequest, memberMappings, memberMappingBusy, memberMappingError, memberProductId, memberPlanId, memberMappingEnabled, memberMappingRequest, servicePlans, planBusy, planError, planRequest, subscriptions, selectedSubscription, backupSite, backupList, backupItems, backupBusy, backupError, backupScope, backupRetentionDays, backupSelected, restoreConfirm, backupExports, backupScheduleEnabled, backupScheduleScope, backupCadence, backupDayOfWeek, backupTimeUtc, backupScheduleRetention, backupNextRunUtc, backupRequest, loadBackupItems, restoreBackup, backupScheduleRequest, backupExportRequest, loadBackupExports, downloadBackupExport, backupStorageServer, backupStorageBusy, backupStorageError, backupStorageProvider, backupStorageEndpoint, backupStorageRegion, backupStorageBucket, backupStoragePrefix, backupStorageEnabled, backupStorageAdmin, databaseSite, databaseList, databaseEngines, databaseBusy, databaseError, databaseEngine, databaseQuotaMb, databaseCredential, databaseRequest, revealDatabaseCredential, databaseServer, serverDatabaseEngines, databaseAdminBusy, databaseAdminError, newDatabaseEngine, newDatabaseVersion, databaseEngineAdmin, deleteDatabaseEngine, serviceSite, fileOps, fileBusy, fileError, fileResultText, loadFileOps, queueFileOp, loadFileResult, transferAccess, transferBusy, transferError, transferProtocol, transferLogin, transferKey, transferPort, transferEnabled, transferCredential, transferRequest, activateFtp, revealFtpCredential, httpRules, ruleBusy, ruleError, ruleKind, ruleSource, ruleTarget, ruleStatus, ruleRequest, scheduledTasks, taskBusy, taskError, taskName, taskActionKind, taskActionValue, taskScheduleKind, taskScheduleValue, taskEnabled, taskRequest, ensureServiceWebsites, sslSite, sslView, sslBusy, sslError, sslSettings, runtimeServer, serverRuntimes, runtimeBusy, runtimeError, newRuntimeKind, newRuntimeVersion, runtimeAdmin, settingsSite, runtimeOptions, settingsBusy, settingsError, documentRoot, runtimeKind, runtimeVersion, cpuLimitPercent, privateMemoryMb, hostingSettings, resetSettings, operationSite, operations, operationBusy, operationError, websiteOperation, resetOperations, domainSite, domains, domainHost, domainKind, domainBusy, domainError, domainRequest, resetDomains, websiteCatalog, websiteServers, websiteBusy, websiteError, loadWebsites, auditEvents, auditAction, auditOutcome, auditBusy, auditError, loadAudit, recoveryBusy, recoveryResult, recoveryError, recoverExpiredJobs, agentStatusLabels, certificateServer, certificateBase64, page, menuOpen, navGroups, navigate, adminServers, assignedServers, serverBusy, serverError, newServerId, serverTenant, selectedServer, serverRequest, adminTenants, tenantMembers, tenantBusy, tenantError, newTenantId, newTenantName, selectedTenant, selectedMember, tenantRequest, changeMembership, adminAccounts, adminBusy, adminError, newUsername, newPassword, newRole, selectedRoles, roles, adminRequest, createAccount, changeRole, toggleAccount, customers, customerBusy, customerError, customerSearch, customerFormOpen, customerDomainDraft, filteredCustomers, loadCustomers, openCustomer, activeCustomer, closeCustomer, manageCustomerSite, manageCustomerAccess, manageSubscription, openDomainManagement, startCustomerFromDomains, lang, status, devKey, metrics, services, metricsError, username, password, token, principal, authError, signingIn, tenant, server, platform, name, hostname, port, jobs, result, messages, gib, loadMetrics, signIn, signOut, recoveryCode, recoveryMode, recoveryCodes, totpCode, mfaPassword, mfaCode, mfaSecret, mfaBusy, mfaNotice, configureMfa, activeSessions, loadSessions, revokeSession, validate, loadJobs, enqueue, loadServerMetrics, serverMetrics, openSubscriptionSite, cancelFileUpload, uploadProgress, deviceTrustDays, rememberText, warningText, sessionNotice, sessionWarning, sessionSeconds, sessionExtending, sessionCanExtend, sessionExpiresAt, sessionMaxAt, extendSession, trustedDevices, loadDevices, revokeDevice, assignResellerAccess, loginAsTarget, impersonation, openLoginAs, cancelLoginAs, startLoginAs, exitLoginAs, ftpNotice, ftpCreate, ftpUpdate, ftpBulk, switchFtpSite, ftpSites, recoveryReset, mustChange, tempTarget, resetToken, finishEmailReset };
 },
 template:`<main class="panel-shell"><aside class="panel-sidebar" :class="{open:menuOpen}"><div class="brand"><span class="brand-mark" aria-hidden="true">ESC</span><div><strong>Hosting Panel</strong><small>Windows Edition</small></div></div>
 <nav aria-label="Main navigation"><div v-for="group in sidebarGroups(navGroups,principal)" :key="group.en" class="nav-group"><template v-if="(principal && !signInOnly && group.items.some(i=>!i.admin||principal.role==='Admin')) || group.en==='Personal'"><div v-if="group.en!=='Overview'" class="nav-label" role="button" tabindex="0" :aria-expanded="!folded[group.en]" @click="folded[group.en]=!folded[group.en]" @keydown.enter.prevent="$event.target.click()" @keydown.space.prevent="$event.target.click()">{{group[lang]}}<component :is="ChevronDown" :size="15"/></div><div v-show="!folded[group.en]"><template v-for="item in group.items" :key="item.id"><button v-if="(!item.admin || principal?.role==='Admin') && (principal || item.id==='account')" type="button" :class="{active:page===item.id}" :aria-current="page===item.id?'page':undefined" @click="navigate(item.id)"><component :is="icons[item.id]" class="nav-icon" :size="18" aria-hidden="true"/>{{item[lang]}}<span v-if="navCounts[item.id]!==undefined" class="nav-count" aria-hidden="true">{{navCounts[item.id]}}</span><small v-if="item.planned" class="planned-tag">{{lang==='vi'?'Sắp có':'Planned'}}</small></button></template></div></template></div></nav><div class="sidebar-foot">ESC · V.1.1</div></aside>
 <div class="panel-workspace"><header class="panel-topbar"><div class="top-left"><button class="menu-toggle" type="button" @click="menuOpen=!menuOpen" :aria-expanded="menuOpen" aria-label="Menu">☰</button></div><div class="top-right"><div v-if="principal && !signInOnly" class="nav-search"><component :is="Search" :size="18"/><input v-model="navSearch" type="search" :placeholder="lang==='vi'?'Tìm chức năng…':'Find a feature…'" :aria-label="lang==='vi'?'Tìm chức năng':'Find a feature'" @keydown.esc="navSearch=''"><div v-if="navSearch.trim()" class="nav-results"><button v-for="item in navigationMatches()" :key="item.id" type="button" @click="navigate(item.id)">{{item[lang]}}</button><p v-if="!navigationMatches().length">{{lang==='vi'?'Không tìm thấy chức năng':'No matching feature'}}</p></div></div><button v-if="principal?.role==='Admin' && !signInOnly" class="language" :aria-label="lang==='vi'?'Mở cảnh báo':'Open alerts'" @click="navigate('alerts')"><component :is="Bell" :size="17"/></button><span v-if="mfaDisabled && principal?.role==='Admin'" class="mfa-off-badge" data-role="mfa-off" role="status" :title="lang==='vi'?'Xác thực hai lớp đang tạm tắt: mọi tài khoản đăng nhập chỉ bằng mật khẩu; đăng nhập là khách hàng yêu cầu nhập lại mật khẩu quản trị.':'Two-factor authentication is temporarily off: every account signs in with a password only and log in as customer asks for your administrator password again.'">{{lang==='vi'?'MFA tạm tắt':'MFA temporarily off'}}</span><span class="status" :class="status==='ok'?'status-ok':'status-offline'"><span class="status-dot"></span>API {{status}}</span><button v-if="principal" type="button" class="language" @click="navigate('account')">{{username}} · {{principal.role}}</button><button v-if="principal" type="button" class="language" @click="signOut">{{messages[lang].signout}}</button><button class="language" type="button" @click="lang=lang==='vi'?'en':'vi'">{{lang==='vi'?'English':'Tiếng Việt'}}</button></div></header>
 <div v-if="menuOpen" class="mobile-backdrop" @click="menuOpen=false" aria-hidden="true"></div><div class="panel-content"><LoginAsBanner v-if="impersonation" :info="impersonation" :lang="lang" :expires-at="sessionExpiresAt" @exit="exitLoginAs"/><div class="receipt" v-if="receipt" role="status">{{receipt}} <button class="language" @click="receipt=''" :aria-label="lang==='vi'?'Đóng':'Dismiss'">×</button></div><h1>{{navGroups.flatMap(g=>g.items).find(i=>i.id===page)?.[lang] || 'ESC Hosting Panel V.1.1'}}</h1>
 <details v-if="principal && !signInOnly" class="page-help" :key="page"><summary>{{lang==='vi'?'Hướng dẫn sử dụng trang':'How to use this page'}}</summary><p>{{helpText(page,lang)}}</p></details>
 <FleetPanel :key="page" :view="page" v-if="['monitoring','processes','alerts'].includes(page) && !signInOnly && principal?.role==='Admin'" :token="token" :lang="lang" />
 <SslNotices v-if="page==='alerts' && principal?.role==='Admin' && !signInOnly" :key="'ssl-notices'+token" :token="token" :lang="lang"/><PlanExpiryNotices v-if="page==='alerts' && principal?.role==='Admin' && !signInOnly" :key="'plan-notices'+token" :token="token" :lang="lang"/>
 <DashboardPanel @open-site="openSite" v-if="page==='home' && principal && !signInOnly" :principal="principal" :token="token" :tenant="tenant" :lang="lang" :status="status" :version="version" @navigate="navigate" />
 <section v-if="principal && navGroups.flatMap(g=>g.items).some(i=>i.id===page&&i.planned)"><h2>{{lang==='vi'?'Đang phát triển':'Under development'}}</h2><p>{{lang==='vi'?'Chức năng này chưa được triển khai.':'This module is not implemented yet.'}}</p></section>
 <section v-if="page==='audit' && principal?.role==='Admin'"><h2>{{lang==='vi'?'Nhật ký hoạt động':'Audit Log'}}</h2><form @submit.prevent="loadAudit"><div class="fields"><label>{{lang==='vi'?'Loại thao tác (chính xác)':'Action (exact match)'}}<input v-model="auditAction" maxlength="96" placeholder="account.create"></label><label>{{lang==='vi'?'Kết quả':'Outcome'}}<select v-model="auditOutcome"><option value="">{{lang==='vi'?'Tất cả':'All'}}</option><option value="success">{{lang==='vi'?'Thành công':'Success'}}</option><option value="failure">{{lang==='vi'?'Thất bại':'Failure'}}</option><option value="denied">{{lang==='vi'?'Từ chối':'Denied'}}</option></select></label></div><button :disabled="auditBusy">{{lang==='vi'?'Tra cứu':'Search'}}</button></form><p v-if="auditError" role="alert">{{auditError}}</p><p v-if="auditEvents!==null">{{auditEvents.length}} {{lang==='vi'?'bản ghi gần nhất (tối đa 100)':'recent events (up to 100)'}}</p><div class="table-wrap" v-if="auditEvents?.length"><table><thead><tr><th>{{lang==='vi'?'Thời gian':'Time'}}</th><th>{{lang==='vi'?'Tài khoản':'Actor'}}</th><th>{{lang==='vi'?'Thao tác':'Action'}}</th><th>{{lang==='vi'?'Đối tượng':'Target'}}</th><th>{{lang==='vi'?'Kết quả':'Outcome'}}</th><th>Correlation ID</th></tr></thead><tbody><tr v-for="e in auditEvents" :key="e.eventId"><td>{{new Date(e.occurredUtc).toLocaleString(lang==='vi'?'vi-VN':'en-US')}}</td><td>{{e.actorId}}</td><td>{{e.action}}</td><td>{{e.targetId||'—'}}</td><td><span class="status" :class="e.outcome==='success'?'status-ok':'status-offline'">{{e.outcome}}</span></td><td>{{e.correlationId}}</td></tr></tbody></table></div></section>
 <section v-if="page==='recovery' && principal?.role==='Admin'"><h2>{{lang==='vi'?'Khôi phục tác vụ hết hạn':'Expired job recovery'}}</h2><p class="notice">{{lang==='vi'?'Tác vụ hết hạn có thể đã thay đổi IIS. Hệ thống chỉ chuyển chúng sang trạng thái cần kiểm tra, không tự động chạy lại hoặc xóa tài nguyên.':'Expired jobs may have modified IIS. Recovery quarantines them for inspection; it does not replay jobs or delete resources.'}}</p><button :disabled="recoveryBusy" @click="recoverExpiredJobs">{{lang==='vi'?'Xử lý tác vụ hết hạn':'Quarantine expired jobs'}}</button><p v-if="recoveryResult!==null" role="status">{{lang==='vi'?'Số tác vụ đã chuyển trạng thái:':'Jobs quarantined:'}} {{recoveryResult}}</p><p v-if="recoveryError" role="alert">{{recoveryError}}</p><div class="actions"><button type="button" @click="navigate('audit')">{{lang==='vi'?'Tra cứu nhật ký':'View audit log'}}</button><button type="button" @click="navigate('websites')">{{lang==='vi'?'Danh sách tác vụ website':'Website jobs'}}</button></div></section>
 <section v-if="page==='tools' && principal?.role==='Admin'"><ToolsHub :lang="lang" :token="token" :version="version" :status="status" @navigate="navigate"/><div id="tools-api"></div><h2>{{messages[lang].health}}</h2><p class="status" :class="status==='ok' ? 'status-ok' : (status==='offline' ? 'status-offline' : 'status-pending')" role="status"><span class="status-dot" aria-hidden="true"></span>{{status}}</p><label>{{messages[lang].key}}<input type="password" v-model="devKey" autocomplete="off"></label><h3>{{lang==='vi'?'Partner API':'Partner API'}}</h3><p class="notice">{{lang==='vi'?'API key gắn cứng với một khách hàng. Secret chỉ hiển thị đúng lúc tạo; database chỉ lưu SHA-256.':'Each API key is bound to one customer. The secret is shown only at creation; the database stores only SHA-256.'}}</p><form @submit.prevent="partnerClientRequest('create')"><div class="fields"><label>Tenant<input v-model="partnerTenant" maxlength="128" required></label><label>{{lang==='vi'?'Tên client':'Client name'}}<input v-model="partnerName" maxlength="128" required></label><label><input type="checkbox" v-model="partnerRead"> hosting.read</label><label><input type="checkbox" v-model="partnerWrite"> hosting.write</label></div><button :disabled="partnerBusy||!partnerTenant||!partnerName||(!partnerRead&&!partnerWrite)">{{lang==='vi'?'Tạo API key':'Create API key'}}</button><button type="button" :disabled="partnerBusy" @click="partnerClientRequest('list')">{{lang==='vi'?'Tải danh sách':'Load clients'}}</button></form><div v-if="partnerSecret" class="notice"><strong>{{lang==='vi'?'API key — lưu ngay, không thể xem lại:':'API key — save now, it cannot be shown again:'}}</strong><pre>{{partnerSecret}}</pre><button type="button" @click="partnerSecret=''">{{lang==='vi'?'Đã lưu':'I saved it'}}</button></div><p v-if="partnerError" role="alert">{{partnerError}}</p><div class="table-wrap" v-if="partnerClients.length"><table><thead><tr><th>{{lang==='vi'?'Khách hàng':'Customer'}}</th><th>{{lang==='vi'?'Client':'Client'}}</th><th>Prefix</th><th>Scopes</th><th>Status</th><th>{{lang==='vi'?'Dùng gần nhất':'Last used'}}</th><th></th></tr></thead><tbody><tr v-for="p in partnerClients" :key="p.clientId"><td>{{p.tenantId}}</td><td>{{p.clientName}}</td><td><code>{{p.keyPrefix}}…</code></td><td>{{p.scopes.join(', ')}}</td><td>{{p.enabled?'enabled':'disabled'}}</td><td>{{p.lastUsedUtc?new Date(p.lastUsedUtc).toLocaleString(lang==='vi'?'vi-VN':'en-US'):'—'}}</td><td><button type="button" :disabled="partnerBusy" @click="partnerClientRequest('toggle',p)">{{p.enabled?(lang==='vi'?'Thu hồi':'Revoke'):(lang==='vi'?'Bật lại':'Enable')}}</button></td></tr></tbody></table></div></section>
 <ServerManagement v-if="SERVER_VIEWS.includes(page) && principal?.role==='Admin' && !signInOnly" :key="token" :token="token" :lang="lang" :view="page" @navigate="navigate"/>
 <section v-if="page==='monitoring' && principal?.role==='Admin'"><h2>{{messages[lang].metrics}}</h2><button type="button" @click="loadMetrics">{{messages[lang].load}}</button><p v-if="metricsError" role="alert">{{metricsError}}</p><div v-if="metrics"><p>{{metrics.machineName}} · {{metrics.collectedAtUtc}}</p><p v-if="metrics.cpuPercent !== null">CPU: {{metrics.cpuPercent}}%</p><p v-if="metrics.memory">{{messages[lang].memory}}: {{gib(metrics.memory.availableBytes)}} / {{gib(metrics.memory.totalBytes)}}</p><p v-for="service in services" :key="service.name">{{service.name}}: {{stateLabel(service.state,lang)}}</p><p v-for="disk in metrics.disks" :key="disk.name">{{disk.name}} — {{messages[lang].disk}}: {{gib(disk.availableBytes)}} / {{gib(disk.totalBytes)}}</p></div></section>
 <TempPasswordDialog v-if="tempTarget" :lang="lang" :token="token" :target="tempTarget" :mfa-disabled="mfaDisabled" @close="tempTarget=null" @done="loadCustomers();adminRequest()"/>
 <EmailSettings v-if="page==='emailSettings' && principal?.role==='Admin' && !signInOnly" :key="token" :token="token" :lang="lang"/>
 <LoginAsDialog v-if="loginAsTarget" :token="token" :lang="lang" :target="loginAsTarget" :mfa-disabled="mfaDisabled" :finish="startLoginAs" @cancel="cancelLoginAs"/>
<div v-if="principal && sessionWarning" class="session-warning" role="alert"><span>{{warningText()}}</span><button v-if="sessionCanExtend" type="button" :disabled="sessionExtending" @click="extendSession(true)">{{lang==='vi'?'Giữ đăng nhập':'Stay signed in'}}</button><button type="button" @click="signOut()">{{messages[lang].signout}}</button></div>
 <ForcePasswordChange v-if="principal && mustChange" :lang="lang" :token="token" @changed="mustChange=false;navigate(signInOnly?'account':'home');loadNavCounts()" @signout="signOut"/>
 <section v-if="(page==='account' || !principal) && !(principal && mustChange)" class="account-panel"><h2>{{resetToken||resetting ? (lang==='vi'?'Đặt lại mật khẩu':'Reset password') : signInOnly ? messages[lang].signin : messages[lang].login}}</h2>
 <ResetByEmail v-if="resetToken && !principal" :lang="lang" :token="resetToken" @done="finishEmailReset" @back="resetToken=''"/>
 <ForgotPassword v-else-if="resetting && !principal && !recoveryReset" :lang="lang" :initial-username="username" @back="resetting=false" @recovery="recoveryReset=true"/>
 <PasswordReset v-else-if="resetting && !principal" :lang="lang" :initial-username="username" @back="recoveryReset=false;resetting=false" @changed="user=>{username=user;resetDone=true;resetting=false;useMfa=true;rememberedUntil=''}"/>
 <form v-else-if="!principal" v-show="!restoring" @submit.prevent="resetDone=false;signIn()">
 <p role="alert" class="notice" v-if="sessionNotice==='expired'">{{lang==='vi'?'Phiên đăng nhập đã hết hạn nên bạn đã được đăng xuất. Vui lòng đăng nhập lại.':'Your session expired and you were signed out. Please sign in again.'}}</p><p role="alert" class="notice" v-else-if="sessionNotice==='device'">{{lang==='vi'?'Thiết bị đã ghi nhớ đã hết hạn hoặc bị thu hồi. Vui lòng đăng nhập lại bằng mật khẩu và mã MFA.':'The remembered device expired or was revoked. Please sign in again with your password and MFA code.'}}</p><p role="status" v-if="resetDone">{{lang==='vi'?'Đã đổi mật khẩu. Hãy đợi mã xác thực tiếp theo rồi đăng nhập lại.':'Password changed. Wait for the next authenticator code and sign in again.'}}</p><label>{{messages[lang].username}}<input v-model="username" autocomplete="username" required></label><label>{{messages[lang].password}}<input type="password" v-model="password" autocomplete="current-password" required></label><label v-if="!mfaDisabled && !mfaRequired && !recoveryMode"><input type="checkbox" v-model="useMfa">{{lang==='vi'?'Dùng mã xác thực (nếu đã đăng ký MFA)':'Use authenticator code (if enrolled)'}}</label><label v-if="!mfaDisabled"><input type="checkbox" v-model="recoveryMode">{{lang==='vi'?'Dùng mã khôi phục':'Use recovery code'}}</label><label v-if="!mfaDisabled && !recoveryMode && (mfaRequired || useMfa)">{{mfaRequired?(lang==='vi'?'Mã xác thực MFA':'MFA authenticator code'):(lang==='vi'?'Mã xác thực (nếu đã bật MFA)':'Authenticator code (if enabled)')}}<input v-model="totpCode" :required="mfaRequired || useMfa" inputmode="numeric" autocomplete="one-time-code" maxlength="6" pattern="[0-9]{6}"></label><label v-if="!mfaDisabled && recoveryMode">{{lang==='vi'?'Mã khôi phục':'Recovery code'}}<input type="password" v-model="recoveryCode" autocomplete="off" maxlength="32" pattern="[0-9a-fA-F]{32}" required></label><label v-if="!mfaDisabled && deviceTrustDays && !recoveryMode && (useMfa||mfaRequired)"><input type="checkbox" v-model="remember">{{rememberText()}}</label>
 <button :disabled="signingIn">{{messages[lang].signin}}</button>
 <button class="forgot-link" type="button" :disabled="signingIn" @click="password='';totpCode='';recoveryCode='';recoveryMode=false;authError='';resetDone=false;recoveryReset=false;resetting=true">
 <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true"><rect x="5" y="10" width="14" height="11" rx="2"/><path d="M8 10V7a4 4 0 0 1 8 0v3"/></svg>{{lang==='vi'?'Quên mật khẩu?':'Forgot password?'}}</button>
 </form><div v-else><p v-if="rememberedUntil">{{lang==='vi'?'Thiết bị này được ghi nhớ đến':'This device is remembered until'}} {{new Date(rememberedUntil).toLocaleString(lang==='vi'?'vi-VN':'en-US')}}</p>
 <p v-if="sessionExpiresAt">{{lang==='vi'?'Phiên hiện tại hết hạn nếu không hoạt động lúc':'Session ends if idle at'}} {{new Date(sessionExpiresAt).toLocaleTimeString(lang==='vi'?'vi-VN':'en-US')}} · {{lang==='vi'?'giới hạn tối đa':'hard limit'}} {{new Date(sessionMaxAt).toLocaleTimeString(lang==='vi'?'vi-VN':'en-US')}}</p>
 <AccountUsage v-if="principal.role!=='Admin'&&!signInOnly" :tenant="tenant" :token="token" :lang="lang"/><p>{{messages[lang].session}}: {{principal.id}} · {{principal.role}}</p><button type="button" @click="signOut">{{messages[lang].signout}}</button><button type="button" @click="loadSessions">{{lang==='vi'?'Quản lý phiên':'Manage sessions'}}</button><ul><li v-for="s in activeSessions" :key="s.sessionId">{{s.createdUtc}} — {{s.expiresUtc}} {{s.current ? (lang==='vi'?'Phiên hiện tại':'Current session') : ''}} <button type="button" @click="revokeSession(s)">{{lang==='vi'?'Thu hồi':'Revoke'}}</button></li></ul><template v-if="deviceTrustDays"><h3>{{lang==='vi'?'Thiết bị tin cậy':'Trusted devices'}}</h3><p v-if="!trustedDevices.length" class="notice">{{lang==='vi'?'Chưa có thiết bị nào được ghi nhớ.':'No remembered devices.'}}</p><ul><li v-for="d in trustedDevices" :key="d.deviceId">{{d.label}} · {{lang==='vi'?'dùng gần nhất':'last used'}} {{new Date(d.lastUsedUtc).toLocaleString(lang==='vi'?'vi-VN':'en-US')}} · {{lang==='vi'?'hết hạn':'expires'}} {{new Date(d.expiresUtc).toLocaleDateString(lang==='vi'?'vi-VN':'en-US')}} {{d.current ? (lang==='vi'?'(thiết bị này)':'(this device)') : ''}} <button type="button" @click="revokeDevice(d)">{{lang==='vi'?'Thu hồi':'Revoke'}}</button></li></ul></template><template v-if="!signInOnly && !mfaDisabled"><h3>{{lang==='vi'?'Xác thực hai yếu tố':'Two-factor authentication'}}</h3><form @submit.prevent="configureMfa(!!mfaSecret)"><label>{{messages[lang].password}}<input type="password" v-model="mfaPassword" autocomplete="current-password" required></label><div v-if="mfaSecret"><p>{{lang==='vi'?'Nhập khóa này thủ công vào ứng dụng Authenticator (TOTP, 6 chữ số, 30 giây). Không chia sẻ khóa.':'Enter this key manually in your authenticator (TOTP, six digits, 30 seconds). Do not share it.'}}</p><code>{{mfaSecret}}</code><label>{{lang==='vi'?'Mã xác thực':'Verification code'}}<input v-model="mfaCode" inputmode="numeric" autocomplete="one-time-code" pattern="[0-9]{6}" maxlength="6" required></label></div><button :disabled="mfaBusy">{{mfaSecret?(lang==='vi'?'Xác nhận kích hoạt':'Confirm activation'):(lang==='vi'?'Đăng ký MFA':'Enroll MFA')}}</button><button v-if="mfaSecret" type="button" :disabled="mfaBusy" @click="mfaSecret='';mfaPassword='';mfaCode=''">{{lang==='vi'?'Hủy':'Cancel'}}</button></form></template><p v-else-if="signInOnly">{{lang==='vi'?'Phiên đăng nhập đã xác thực. Các chức năng quản trị đang chờ nghiệm thu.':'Sign-in verified. Management features are pending acceptance.'}}</p></div><p v-if="mfaNotice" role="status">{{mfaNotice}}</p><div v-if="recoveryCodes.length"><p>{{lang==='vi'?'Lưu các mã khôi phục ở nơi an toàn trước khi đăng nhập lại. Mỗi mã dùng một lần và chỉ hiển thị tại đây.':'Save these recovery codes securely before signing in again. Each code is single-use and shown only here.'}}</p><ul><li v-for="code in recoveryCodes" :key="code"><code>{{code}}</code></li></ul><button type="button" @click="recoveryCodes=[]">{{lang==='vi'?'Đã lưu mã':'I saved the codes'}}</button></div><p v-if="authError" role="alert">{{authError}}</p></section>
 <AdminDomainList v-if="page==='domainList' && principal?.role==='Admin' && !signInOnly" :token="token" :lang="lang" @manage="openDomainManagement" @new-customer="startCustomerFromDomains"/>
 <CustomerWorkspace v-if="page==='accounts' && principal?.role==='Admin' && activeCustomer" :key="activeCustomer.accountId+':'+activeCustomer.tenantId"
  :customer="activeCustomer" :token="token" :lang="lang" @back="closeCustomer" @manage="manageCustomerSite" @access="manageCustomerAccess"/>
 <section v-else-if="page==='accounts' && principal?.role==='Admin'" class="customer-page">
 <nav class="crumb" aria-label="breadcrumb">{{lang==='vi'?'Trang chủ':'Home'}} ›</nav>
 <div class="customer-heading"><div><h2>{{lang==='vi'?'Khách hàng':'Customers'}}</h2><p>{{lang==='vi'?'Đây là nơi bạn quản lý tài khoản khách hàng dịch vụ lưu trữ: tạo tài khoản cùng với các thuê bao dịch vụ, quản lý khách hàng hiện tại và khóa hoặc mở khóa tài khoản.':'Manage hosting customer accounts: create accounts together with service subscriptions, manage existing customers, and enable or disable accounts.'}}</p></div></div>
 <div class="plesk-toolbar customer-toolbar"><button type="button" class="primary-button" data-action="add-customer" @click="customerDomainDraft=null;customerFormOpen=!customerFormOpen">{{customerFormOpen?'×':'+ '+(lang==='vi'?'Thêm khách hàng':'Add customer')}}</button>
  <button type="button" class="language" data-action="convert-reseller" :disabled="!custSel.length||custStatusBusy" :title="custSel.length?'':(lang==='vi'?'Chọn ít nhất một khách hàng':'Select at least one customer')" @click="openCustomerConvert">{{lang==='vi'?'Chuyển đổi sang Đại lý':'Convert to Reseller'}}</button>
  <button type="button" class="language" data-action="move-to" :disabled="!custSel.length||custStatusBusy" :title="custSel.length?'':(lang==='vi'?'Chọn ít nhất một khách hàng':'Select at least one customer')" @click="openCustomerMove">{{lang==='vi'?'Di chuyển đến':'Move to'}}</button>
  <span class="status-menu" style="position:relative;display:inline-block"><button type="button" class="language" data-action="set-status" aria-haspopup="menu" :aria-expanded="custStatusMenu" :disabled="!custSel.length||custStatusBusy" :title="custSel.length?'':(lang==='vi'?'Chọn ít nhất một khách hàng':'Select at least one customer')" @click="custStatusMenu=!custStatusMenu">{{lang==='vi'?'Trạng Thái Thay Đổi':'Change status'}}<span aria-hidden="true"> ▾</span></button>
   <ul v-if="custStatusMenu" role="menu" class="status-menu-list" style="position:absolute;z-index:5;margin:0;padding:4px 0;list-style:none;background:#fff;border:1px solid #ccc"><li role="none"><button type="button" role="menuitem" class="language" data-status="active" @click="chooseCustomerStatus('active')">{{lang==='vi'?'Hoạt động':'Active'}}</button></li><li role="none"><button type="button" role="menuitem" class="language" data-status="suspended" @click="chooseCustomerStatus('suspended')">{{lang==='vi'?'Đã đình chỉ':'Suspended'}}</button></li></ul></span>
  <button type="button" class="language" data-action="remove" :disabled="!custSel.length||custStatusBusy" :title="custSel.length?'':(lang==='vi'?'Chọn ít nhất một khách hàng':'Select at least one customer')" @click="openCustomerRemove">{{lang==='vi'?'Gỡ bỏ':'Remove'}}</button>
  <button type="button" class="language" :disabled="customerBusy" @click="loadCustomers">↻ {{lang==='vi'?'Làm mới':'Refresh'}}</button></div>
 <div v-if="custMoveOpen" class="plesk-drawer-backdrop" data-dialog="customer-move" @click.self="closeCustomerMove"><form class="plesk-drawer onboarding-step" role="alertdialog" @submit.prevent>
  <h3>{{lang==='vi'?'Chuyển các khách hàng sang một chủ sở hữu khác':'Move customers to another owner'}}</h3>
  <label>{{lang==='vi'?'Lựa chọn một chủ sở hữu':'Select an owner'}}<select v-model="custMoveOwner"><option value="admin">{{lang==='vi'?'Quản trị viên':'Administrator'}}</option><option v-for="o in custMoveOwners" :key="o.accountId" :value="o.accountId">{{o.username}}</option></select></label>
  <ul><li v-for="r in custSelectedRows" :key="r.accountId">{{custLabel(r)}}</li></ul>
  <p>{{lang==='vi'?'Các khách hàng sẽ được chuyển sang chủ sở hữu đã chọn. Bạn có thể thay đổi gói dịch vụ cho khách hàng. Để giữ nguyên các tài nguyên khả dụng, hãy chọn gói tùy biến.':'The customers will be moved to the selected owner. You can change the plan for the customer. To keep resources available, choose a custom plan.'}}</p>
  <p v-if="custMoveError" role="alert">{{custMoveError}}</p>
  <div class="actions"><button type="button" data-action="confirm-move" :disabled="!customerMoveSupported||custOwnBusy||!custMoveOwner" @click="confirmCustomerMove">{{lang==='vi'?'Đồng ý':'OK'}}</button><button type="button" class="language" :disabled="custOwnBusy" @click="closeCustomerMove">{{lang==='vi'?'Hủy bỏ':'Cancel'}}</button></div>
 </form></div>
 <div v-if="custConvertOpen" class="plesk-drawer-backdrop" data-dialog="customer-convert" @click.self="closeCustomerConvert"><form class="plesk-drawer onboarding-step" role="alertdialog" @submit.prevent>
  <h3>{{lang==='vi'?'Đang chuyển đổi Khách hàng sang Đại lý':'Converting customers to resellers'}}</h3>
  <table><thead><tr><th>{{lang==='vi'?'Khách hàng':'Customer'}}</th><th>{{lang==='vi'?'Gói đại lý':'Reseller plan'}}</th></tr></thead><tbody><tr v-for="r in custSelectedRows" :key="r.accountId"><td>{{custLabel(r)}}</td><td><select v-model="custConvertPlans[r.accountId]" :aria-label="lang==='vi'?'Gói đại lý':'Reseller plan'"><option value="custom">{{lang==='vi'?'Tùy biến':'Custom'}}</option></select></td></tr></tbody></table>
  <p>{{lang==='vi'?'Tài khoản khách hàng sẽ trở thành tài khoản đại lý. Bạn có thể chọn gói đại lý cho các tài khoản được chuyển đổi. Chọn gói Tùy biến để giữ lại toàn bộ tài nguyên, quyền và ứng dụng của tất cả các thuê bao.':'Customer accounts will become reseller accounts. You can choose reseller plans for the converted accounts. Choose the Custom plan to keep all resources, permissions and apps of all subscriptions.'}}</p>
  <p v-if="custConvertError" role="alert">{{custConvertError}}</p>
  <div class="actions"><button type="button" data-action="confirm-convert" :disabled="!customerConvertSupported||custOwnBusy" @click="confirmCustomerConvert">{{lang==='vi'?'Đồng ý':'OK'}}</button><button type="button" class="language" :disabled="custOwnBusy" @click="closeCustomerConvert">{{lang==='vi'?'Hủy bỏ':'Cancel'}}</button></div>
 </form></div>
 <div v-if="custStatusDialog" class="plesk-drawer-backdrop" data-dialog="customer-status" @click.self="closeCustomerStatusDialog"><form class="plesk-drawer onboarding-step" role="alertdialog" @submit.prevent="confirmCustomerStatus">
  <h3>{{custStatusDialog.next==='suspended'?(lang==='vi'?'Đình chỉ các khách hàng đã chọn':'Suspend selected customers'):(lang==='vi'?'Kích hoạt các khách hàng đã chọn':'Activate selected customers')}} ({{custStatusDialog.changing.length+custStatusDialog.unchanged.length}})</h3>
  <p v-if="custStatusDialog.next==='suspended'">{{lang==='vi'?'Tài khoản bị đình chỉ không thể đăng nhập vào panel. Website và thuê bao không bị dừng; hãy đình chỉ thuê bao ở trang Thuê bao nếu cần dừng dịch vụ.':'Suspended accounts cannot sign in to the panel. Websites and subscriptions are not stopped; suspend subscriptions on the Subscriptions page to stop service.'}}</p>
  <p v-else>{{lang==='vi'?'Tài khoản được kích hoạt sẽ đăng nhập lại được vào panel.':'Activated accounts can sign in to the panel again.'}}</p>
  <ul><li v-for="r in custStatusDialog.changing" :key="r.accountId">{{custLabel(r)}}<span v-for="o in custStatusResults.filter(x=>x.accountId===r.accountId)" :key="o.accountId"> — {{o.ok?(lang==='vi'?'Đã đổi':'Changed'):(lang==='vi'?'Lỗi: ':'Failed: ')+o.error}}</span></li></ul>
  <p v-if="custStatusDialog.unchanged.length">{{lang==='vi'?'Đã ở trạng thái này, bỏ qua':'Already in this status, skipped'}}: {{custStatusDialog.unchanged.map(custLabel).join(', ')}}</p>
  <div class="actions"><button v-if="!custStatusResults.length" data-action="confirm-status" :disabled="custStatusBusy||!custStatusDialog.changing.length">{{lang==='vi'?'Xác nhận':'Confirm'}}</button><button type="button" class="language" :disabled="custStatusBusy" @click="closeCustomerStatusDialog">{{custStatusResults.length?(lang==='vi'?'Đóng':'Close'):(lang==='vi'?'Hủy':'Cancel')}}</button></div>
 </form></div>
 <div v-if="custRemoveOpen" class="plesk-drawer-backdrop" data-dialog="customer-remove" @click.self="closeCustomerRemove"><form class="plesk-drawer onboarding-step" role="alertdialog" @submit.prevent>
  <h3>{{custSelectedRows.length===1?(lang==='vi'?'Bạn có chắc muốn gỡ bỏ khách hàng ':'Remove customer ')+custLabel(custSelectedRows[0])+(lang==='vi'?' không?':'?'):(lang==='vi'?'Bạn có chắc muốn gỡ bỏ '+custSelectedRows.length+' khách hàng đã chọn không?':'Remove the '+custSelectedRows.length+' selected customers?')}}</h3>
  <ul><li v-for="r in custSelectedRows" :key="r.accountId">{{custLabel(r)}}<span v-if="r.subscriptionNames"> — {{r.subscriptionNames}}</span></li></ul>
  <p>⚠ {{lang==='vi'?'Gỡ bỏ khách hàng sẽ xóa các thuê bao, website, cơ sở dữ liệu và tệp của họ và không thể khôi phục, do đó chúng tôi cần bạn xác nhận.':'Removing a customer deletes their subscriptions, websites, databases and files and cannot be undone, so we need your confirmation.'}}</p>
  <label class="check"><input type="checkbox" v-model="custRemoveConfirm"> {{lang==='vi'?'Tôi xác nhận tôi muốn xóa các khách hàng được chọn.':'I confirm I want to delete the selected customers.'}}</label>
  <p v-if="!customerRemoveSupported" data-role="remove-note" role="status">{{lang==='vi'?'Chưa thể gỡ bỏ: hệ thống chưa có API xóa khách hàng an toàn (xóa website IIS, CSDL, tệp, sao lưu cần quy trình riêng có sao lưu trước và nhật ký). Hộp thoại này chỉ để xem trước.':'Removal is not available yet: there is no safe delete API (IIS sites, databases, files and backups need a dedicated flow with a backup first and an audit trail). This dialog is a preview only.'}}</p>
  <div class="actions"><button type="button" data-action="confirm-remove" :disabled="!custCanRemove">{{lang==='vi'?'Có, gỡ bỏ':'Yes, remove'}}</button><button type="button" class="language" autofocus @click="closeCustomerRemove">{{lang==='vi'?'Không':'No'}}</button></div>
 </form></div>
 <CustomerOnboarding v-if="customerFormOpen" :token="token" :lang="lang" :initial-domain="customerDomainDraft?.domain" :initial-temporary="customerDomainDraft?.temporary" @created="data=>{tenant=data.tenantId;customerFormOpen=false;customerDomainDraft=null;loadCustomers();adminRequest()}"/>
 <div class="customer-list-toolbar"><label>{{lang==='vi'?'Tìm khách hàng':'Search customers'}}<input v-model.trim="customerSearch" type="search" :placeholder="lang==='vi'?'Tên, tài khoản, domain hoặc gói':'Name, login, domain or plan'"></label></div>
 <details class="advanced-filters" data-role="customer-advanced-filters" :open="custAdvCount>0"><summary>{{lang==='vi'?'Bộ lọc nâng cao':'Advanced filters'}}<span v-if="custAdvCount"> ({{custAdvCount}})</span></summary>
 <div class="fields">
  <label>{{lang==='vi'?'Trạng thái':'Status'}}<select v-model="custAdv.status"><option value="">{{lang==='vi'?'Tất cả':'All'}}</option><option value="active">{{lang==='vi'?'Hoạt động':'Active'}}</option><option value="suspended">{{lang==='vi'?'Đã đình chỉ':'Suspended'}}</option></select></label>
  <label>{{lang==='vi'?'Nhà cung cấp':'Provider'}}<input v-model.trim="custAdv.provider" :placeholder="lang==='vi'?'Tên đại lý, hoặc “admin”':'Reseller name, or “admin”'"></label>
  <label>{{lang==='vi'?'Thuê bao':'Subscriptions'}}<select v-model="custAdv.subscriptions"><option value="">{{lang==='vi'?'Tất cả':'All'}}</option><option value="with">{{lang==='vi'?'Có thuê bao':'Has subscriptions'}}</option><option value="without">{{lang==='vi'?'Chưa có thuê bao':'No subscriptions'}}</option></select></label>
  <label>{{lang==='vi'?'Ngày thiết đặt từ':'Created from'}}<input type="date" v-model="custAdv.createdFrom"></label>
  <label>{{lang==='vi'?'đến':'to'}}<input type="date" v-model="custAdv.createdTo"></label>
 </div><button type="button" class="language" data-action="reset-customer-filters" :disabled="!custAdvCount" @click="custAdv=emptyCustomerFilters()">{{lang==='vi'?'Đặt lại bộ lọc':'Reset filters'}}</button></details>
 <div class="plesk-listbar"><span>{{lang==='vi'?'Tổng cộng':'Total'}} {{filteredCustomers.length}} {{lang==='vi'?'mục':'items'}}</span><span v-if="custPages>1">{{lang==='vi'?'Trang':'Page'}}: <button v-for="n in custPages" :key="n" type="button" class="linklike" :aria-current="n===custPageNo?'page':null" @click="custPageNo=n">{{n}}</button></span><span>{{lang==='vi'?'Các mục trên mỗi trang':'Items per page'}}: <button v-for="n in [10,25,100,0]" :key="n" type="button" class="linklike" :aria-current="n===custPageSize?'true':null" @click="custPageSize=n">{{n===0?(lang==='vi'?'Tất cả':'All'):n}}</button></span></div>
 <p v-if="customerError" role="alert">{{customerError}}</p><p v-if="customerBusy" class="notice">{{lang==='vi'?'Đang tải danh sách khách hàng…':'Loading customers…'}}</p>
 <div v-if="filteredCustomers.length" class="table-wrap customer-table"><table><thead><tr><th class="chk"><input type="checkbox" :checked="custAllSelected" @change="toggleAllCustomers" :aria-label="lang==='vi'?'Chọn tất cả':'Select all'"></th><th>{{lang==='vi'?'Tên khách hàng':'Customer name'}} ↑</th><th>{{lang==='vi'?'Thuê bao':'Subscriptions'}}</th><th>{{lang==='vi'?'Ngày thiết đặt':'Setup date'}}</th><th>{{lang==='vi'?'Nhà cung cấp':'Provider'}}</th><th></th></tr></thead><tbody><tr v-for="c in pagedCustomers" :key="c.accountId+':'+(c.tenantId||'')"><td class="chk"><input type="checkbox" v-model="custSel" :value="c.accountId" :aria-label="custLabel(c)"></td><td><span class="plesk-state" :class="c.enabled?'on':'off'" :title="c.enabled?(lang==='vi'?'Hoạt động':'Active'):(lang==='vi'?'Đã đình chỉ':'Suspended')" role="img" :aria-label="c.enabled?(lang==='vi'?'Hoạt động':'Active'):(lang==='vi'?'Đã đình chỉ':'Suspended')">{{c.enabled?'✔':'‖'}}</span> <a href="#" class="plesk-link" @click.prevent="c.tenantId&&openCustomer(c)"><strong>{{custLabel(c)}}</strong></a><br><small>{{c.username}}</small><template v-if="c.hostnames"><br><small data-col="hostnames">{{c.hostnames}}</small></template></td><td>{{c.subscriptionNames||'—'}}</td><td>{{new Date(c.createdUtc).toLocaleDateString(lang==='vi'?'vi-VN':'en-US')}}</td><td data-col="provider">{{customerProvider(c,lang==='vi'?'Quản trị viên':'Administrator')}}</td><td><button type="button" class="linklike" data-action="login-as" :disabled="!c.enabled" :title="c.enabled?'':(lang==='vi'?'Tài khoản đang bị đình chỉ.':'This account is suspended.')" @click="openLoginAs({accountId:c.accountId,username:c.username,role:'Customer'})">{{lang==='vi'?'Đăng nhập là khách hàng':'Log in as customer'}}</button> <button type="button" class="linklike" data-action="temp-password" @click="tempTarget={accountId:c.accountId,username:c.username}">{{lang==='vi'?'Mật khẩu':'Password'}}</button></td></tr></tbody></table></div>
 <p v-else-if="!customerBusy&&!customerError" class="notice">{{lang==='vi'?'Chưa có khách hàng phù hợp.':'No matching customers.'}}</p>
 <details class="advanced-accounts"><summary>{{lang==='vi'?'Quản trị tài khoản nâng cao':'Advanced account administration'}}</summary>
 <form @submit.prevent="createAccount"><div class="fields"><label>{{messages[lang].username}}<input v-model="newUsername" autocomplete="off" minlength="3" maxlength="64" pattern="[a-z0-9._-]+" required></label><label>{{messages[lang].password}}<input type="password" v-model="newPassword" autocomplete="new-password" minlength="12" maxlength="1024" required></label><label>{{lang==='vi'?'Vai trò':'Role'}}<select v-model="newRole"><option v-for="role in roles" :key="role">{{role}}</option></select></label></div><button :disabled="adminBusy">{{lang==='vi'?'Tạo tài khoản':'Create account'}}</button></form>
 <button type="button" :disabled="adminBusy" @click="adminRequest()">{{lang==='vi'?'Tải danh sách tài khoản':'Load accounts'}}</button><p v-if="adminError" role="alert">{{adminError}}</p>
 <ul><li v-for="a in adminAccounts" :key="a.accountId"><strong>{{a.username}}</strong> · {{a.role}} · {{a.enabled?(lang==='vi'?'Hoạt động':'Enabled'):(lang==='vi'?'Đã khóa':'Disabled')}} <select v-model="selectedRoles[a.accountId]" :disabled="adminBusy || a.accountId===principal.id" :aria-label="lang==='vi'?'Vai trò':'Role'"><option v-for="role in roles" :key="role">{{role}}</option></select><button type="button" :disabled="adminBusy || a.accountId===principal.id || selectedRoles[a.accountId]===a.role" @click="changeRole(a)">{{lang==='vi'?'Đổi vai trò':'Change role'}}</button><button type="button" :disabled="adminBusy || a.accountId===principal.id" @click="toggleAccount(a)">{{a.enabled?(lang==='vi'?'Khóa':'Disable'):(lang==='vi'?'Mở khóa':'Enable')}}</button><button type="button" data-action="temp-password" :disabled="adminBusy || a.accountId===principal.id" @click="tempTarget={accountId:a.accountId,username:a.username}">{{lang==='vi'?'Mật khẩu tạm / email':'Temp password / email'}}</button></li></ul></details></section>
 <SubUsers v-if="page==='account' && principal?.role==='Customer' && !signInOnly && !(principal && mustChange)" :key="'sub-users'+token+tenant" :token="token" :tenant="tenant" :lang="lang"/>
 <SslOverviewPage v-if="page==='sslOverview' && principal?.role==='Admin'" :key="token" :token="token" :lang="lang"/>
 <PleskImportPage v-if="page==='pleskImport' && principal?.role==='Admin'" :key="token" :token="token" :lang="lang" :principal="principal"/>
 <ResellersPage v-if="page==='resellers' && principal?.role==='Admin'" :key="token" :token="token" :lang="lang" :principal="principal" @assign-access="assignResellerAccess" @login-as="openLoginAs"/>
 <section v-if="page==='tenants' && principal?.role==='Admin'"><h2>{{lang==='vi'?'Quyền truy cập khách hàng':'Customer access'}}</h2>
 <form @submit.prevent="tenantRequest('create')"><div class="fields"><label>{{lang==='vi'?'Mã khách hàng':'Customer ID'}}<input v-model="newTenantId" maxlength="128" required></label><label>{{lang==='vi'?'Tên hiển thị':'Display name'}}<input v-model="newTenantName" maxlength="200" required></label></div><button :disabled="tenantBusy">{{lang==='vi'?'Tạo khách hàng':'Create customer'}}</button></form>
 <button type="button" :disabled="tenantBusy" @click="tenantRequest('list')">{{lang==='vi'?'Tải danh sách khách hàng':'Load customers'}}</button>
 <label>{{lang==='vi'?'Chọn khách hàng':'Select customer'}}<select v-model="selectedTenant" :disabled="tenantBusy" @change="tenantMembers=[];tenantRequest('members')"><option value="">—</option><option v-for="t in adminTenants" :key="t.tenantId" :value="t.tenantId">{{t.displayName}} ({{t.tenantId}})</option></select></label>
 <div v-if="selectedTenant"><h3>{{lang==='vi'?'Thành viên':'Members'}}</h3><button type="button" :disabled="adminBusy" @click="adminRequest()">{{lang==='vi'?'Tải danh sách tài khoản':'Load accounts'}}</button><label>{{lang==='vi'?'Tài khoản':'Account'}}<select v-model="selectedMember" :disabled="tenantBusy"><option value="">—</option><option v-for="a in adminAccounts.filter(x=>x.role==='Reseller'||x.role==='Customer')" :key="a.accountId" :value="a.accountId">{{a.username}} ({{a.role}})</option></select></label><button type="button" :disabled="tenantBusy || !selectedMember" @click="changeMembership('assign',selectedMember)">{{lang==='vi'?'Cấp quyền':'Assign'}}</button><ul><li v-for="m in tenantMembers" :key="m.accountId">{{m.username}} · {{m.role}} <button type="button" :disabled="tenantBusy" @click="changeMembership('remove',m.accountId)">{{lang==='vi'?'Thu hồi quyền':'Remove'}}</button></li></ul></div><p v-if="tenantError" role="alert">{{tenantError}}</p></section>
 <section v-if="page==='servers' && principal?.role==='Admin'"><h2>{{lang==='vi'?'Danh sách máy chủ Windows':'Windows server registry'}}</h2><p class="notice">{{lang==='vi'?'Panel tự chọn máy chủ có Agent đang kết nối khi cấp hosting. Máy chủ mới cần cài Agent và xác thực chứng chỉ một lần.':'The panel selects a connected Agent automatically when assigning hosting. A new server needs one-time Agent installation and certificate verification.'}}</p><details><summary>{{lang==='vi'?'Đăng ký máy chủ thủ công':'Manual server registration'}}</summary><form @submit.prevent="serverRequest('register')"><label>{{lang==='vi'?'Mã máy chủ':'Server ID'}}<input v-model="newServerId" maxlength="128" required></label><button :disabled="serverBusy">{{lang==='vi'?'Đăng ký máy chủ':'Register server'}}</button></form></details><div class="actions"><button :disabled="databaseAdminBusy||!adminServers.some(s=>s.enabled&&s.certificateAssigned&&s.agentStatus==='online')" @click="databaseEngineAdmin(adminServers.find(s=>s.enabled&&s.certificateAssigned&&s.agentStatus==='online').serverId)">{{lang==='vi'?'Đăng ký máy chủ DB':'Register database server'}}</button><button :disabled="serverBusy" @click="serverRequest('list')">{{lang==='vi'?'Tải máy chủ':'Load servers'}}</button><button :disabled="tenantBusy" @click="tenantRequest('list')">{{lang==='vi'?'Tải khách hàng':'Load customers'}}</button></div><div class="table-wrap"><table><thead><tr><th>Server ID</th><th>{{lang==='vi'?'Trạng thái':'Status'}}</th><th>{{lang==='vi'?'Chứng chỉ':'Certificate'}}</th><th>Agent</th><th>{{lang==='vi'?'Kết nối cuối':'Last seen'}}</th><th>{{lang==='vi'?'Thao tác':'Actions'}}</th></tr></thead><tbody><tr v-for="s in adminServers" :key="s.serverId"><td>{{s.serverId}}</td><td>{{s.enabled?(lang==='vi'?'Hoạt động':'Enabled'):(lang==='vi'?'Chưa kích hoạt':'Disabled')}}</td><td>{{s.certificateAssigned?(lang==='vi'?'Đã gán':'Assigned'):(lang==='vi'?'Chưa gán':'Unassigned')}}</td><td><span class="status" :class="s.agentStatus==='online'?'status-ok':s.agentStatus==='offline'?'status-offline':''"><span class="status-dot" aria-hidden="true"></span>{{agentStatusLabels[lang][s.agentStatus] || '—'}}</span></td><td>{{s.lastSeenUtc ? new Date(s.lastSeenUtc).toLocaleString(lang==='vi'?'vi-VN':'en-US') : '—'}}</td><td><div class="actions"><button v-if="websiteFirewallEnabled" type="button" :disabled="serverBusy" @click="firewallServer=s.serverId">Firewall</button><button type="button" :disabled="serverBusy" @click="runtimeAdmin(s.serverId)">{{lang==='vi'?'Runtimes':'Runtimes'}}</button><button type="button" :disabled="serverBusy" @click="databaseEngineAdmin(s.serverId)">{{lang==='vi'?'Máy chủ DB':'Database server'}}</button><button type="button" :disabled="serverBusy" @click="backupStorageAdmin(s.serverId)">{{lang==='vi'?'Backup Storage':'Backup Storage'}}</button><button type="button" :disabled="serverBusy" @click="certificateServer=s.serverId;certificateBase64=''">{{lang==='vi'?'Gán chứng chỉ':'Assign certificate'}}</button><button type="button" :disabled="serverBusy||!s.certificateAssigned" @click="serverRequest('revoke',s.serverId)">{{lang==='vi'?'Thu hồi':'Revoke'}}</button><button type="button" :disabled="serverBusy||(!s.enabled&&!s.certificateAssigned)" @click="serverRequest(s.enabled?'disable':'enable',s.serverId)">{{s.enabled?(lang==='vi'?'Vô hiệu hóa':'Disable'):(lang==='vi'?'Kích hoạt':'Enable')}}</button><button v-if="!s.enabled&&!s.certificateAssigned" type="button" :disabled="serverBusy" @click="serverRequest('delete',s.serverId)">{{lang==='vi'?'Xóa server tạo nhầm':'Delete unused server'}}</button></div></td></tr></tbody></table></div><WebsiteFirewallPanel v-if="websiteFirewallEnabled && firewallServer" :key="firewallServer" :server-id="firewallServer" :token="token" :lang="lang" @close="firewallServer=''" /><form v-if="certificateServer" @submit.prevent="serverRequest('certificate',certificateServer)"><h3>{{lang==='vi'?'Chứng chỉ công khai':'Public certificate'}} · {{certificateServer}}</h3><p class="notice">{{lang==='vi'?'Chỉ nhập chứng chỉ công khai DER mã hóa Base64 do CA lab cấp. Không nhập khóa riêng hoặc PFX.':'Use only a lab CA-issued public DER certificate encoded as Base64. Never enter a private key or PFX.'}}</p><label>Base64<textarea v-model="certificateBase64" maxlength="32768" rows="5" required></textarea></label><div class="actions"><button :disabled="serverBusy">{{lang==='vi'?'Lưu chứng chỉ':'Save certificate'}}</button><button type="button" :disabled="serverBusy" @click="certificateServer='';certificateBase64=''">{{lang==='vi'?'Hủy':'Cancel'}}</button></div></form><div v-if="runtimeServer"><h3>{{lang==='vi'?'PHP / ASP.NET trên máy chủ':'Server PHP / ASP.NET'}} · {{runtimeServer}}</h3><form @submit.prevent="runtimeAdmin(runtimeServer,true)"><div class="fields"><label>{{lang==='vi'?'Runtime':'Runtime'}}<select v-model="newRuntimeKind"><option value="php">PHP FastCGI</option><option value="aspnet48">ASP.NET 4.8</option><option value="aspnetcore">ASP.NET Core Hosting Bundle</option></select></label><label v-if="newRuntimeKind==='php'">Version<input v-model="newRuntimeVersion" maxlength="16" placeholder="8.4" required></label></div><button :disabled="runtimeBusy">{{lang==='vi'?'Đăng ký capability':'Register capability'}}</button></form><p v-if="runtimeError" role="alert">{{runtimeError}}</p><ul><li v-for="r in serverRuntimes" :key="r.runtimeKind+':'+r.runtimeVersion">{{r.runtimeKind}} {{r.runtimeVersion||''}} · {{r.enabled?(lang==='vi'?'Bật':'Enabled'):(lang==='vi'?'Tắt':'Disabled')}} <button type="button" :disabled="runtimeBusy" @click="runtimeAdmin(runtimeServer,true,r)">{{r.enabled?(lang==='vi'?'Tắt':'Disable'):(lang==='vi'?'Bật':'Enable')}}</button></li></ul><button type="button" @click="runtimeServer='';serverRuntimes=[]">{{lang==='vi'?'Đóng':'Close'}}</button></div><div v-if="databaseServer" class="db-registration"><h3>{{lang==='vi'?'SQL Server / MySQL / MariaDB':'SQL Server / MySQL / MariaDB'}} · {{databaseServer}}</h3><p class="notice">{{lang==='vi'?'Agent tự nhận diện engine cơ sở dữ liệu có kết nối cục bộ hợp lệ. Chỉ khai báo thủ công khi cần.':'The Agent detects database engines with a working local connection. Register manually only when needed.'}}</p><form @submit.prevent="databaseEngineAdmin(databaseServer,true)"><fieldset :disabled="databaseAdminBusy"><legend>{{lang==='vi'?'Đăng ký máy chủ cơ sở dữ liệu':'Register database server'}}</legend><label>{{lang==='vi'?'Máy chủ Windows có Agent':'Windows Agent host'}}<select :value="databaseServer" @change="databaseEngineAdmin($event.target.value)" required><option v-for="s in adminServers" :key="s.serverId" :value="s.serverId" :disabled="!s.enabled||!s.certificateAssigned">{{s.serverId}} · {{s.agentStatus}}</option></select></label><div class="fields"><label>{{lang==='vi'?'Loại cơ sở dữ liệu':'Database type'}}<select v-model="newDatabaseEngine" @change="newDatabaseVersion=''"><option value="sqlserver">SQL Server</option><option value="mysql">MySQL</option><option value="mariadb">MariaDB</option></select></label><label>{{lang==='vi'?'Phiên bản':'Version'}}<input v-model.trim="newDatabaseVersion" maxlength="32" :placeholder="newDatabaseEngine==='sqlserver'?'2022':newDatabaseEngine==='mysql'?'8.4':'11.8'" required></label></div><p>{{lang==='vi'?'Xác thực do Agent quản lý trên máy đã chọn. Thao tác này chỉ đăng ký dịch vụ đã cài.':'The Agent handles credentials. Register an installed service only.'}}</p><button :disabled="!newDatabaseVersion.trim()||serverDatabaseEngines.some(e=>e.engine===newDatabaseEngine)||!adminServers.some(s=>s.serverId===databaseServer&&s.enabled&&s.certificateAssigned&&s.agentStatus==='online')">{{lang==='vi'?'Đăng ký máy chủ DB':'Register database server'}}</button> <button type="button" @click="newDatabaseVersion='';databaseServer='';serverDatabaseEngines=[]">{{lang==='vi'?'Hủy bỏ':'Cancel'}}</button></fieldset></form><p v-if="databaseAdminError" role="alert">{{databaseAdminError}}</p><ul><li v-for="e in serverDatabaseEngines" :key="e.engine">{{e.engine}} {{e.version}} · {{e.enabled?(lang==='vi'?'Bật':'Enabled'):(lang==='vi'?'Tắt':'Disabled')}} <button type="button" :disabled="databaseAdminBusy" @click="databaseEngineAdmin(databaseServer,true,e)">{{e.enabled?(lang==='vi'?'Tắt':'Disable'):(lang==='vi'?'Bật':'Enable')}}</button> <button type="button" :disabled="databaseAdminBusy" @click="deleteDatabaseEngine(databaseServer,e.engine)">{{lang==='vi'?'Xóa':'Delete'}}</button></li></ul><button type="button" @click="databaseServer='';serverDatabaseEngines=[]">{{lang==='vi'?'Đóng':'Close'}}</button></div><div v-if="backupStorageServer"><h3>Backup Storage · {{backupStorageServer}}</h3><p class="notice">{{lang==='vi'?'Credential S3 không nhập tại đây; chỉ cấu hình trên Windows Agent bằng biến môi trường.':'S3 credentials are never entered here; configure them only on the Windows Agent environment.'}}</p><form @submit.prevent="backupStorageAdmin(backupStorageServer,true)"><div class="fields"><label>Provider<select v-model="backupStorageProvider"><option value="local">Local</option><option value="s3">S3-compatible</option></select></label><label v-if="backupStorageProvider==='s3'">Endpoint<input v-model="backupStorageEndpoint" maxlength="512" placeholder="https://s3.example.vn"></label><label v-if="backupStorageProvider==='s3'">Region<input v-model="backupStorageRegion" maxlength="64" placeholder="ap-southeast-1"></label><label v-if="backupStorageProvider==='s3'">Bucket<input v-model="backupStorageBucket" maxlength="128" required></label><label>Prefix<input v-model="backupStoragePrefix" maxlength="128" required></label></div><label><input type="checkbox" v-model="backupStorageEnabled">{{lang==='vi'?'Bật storage này':'Enable this storage'}}</label><button :disabled="backupStorageBusy">{{lang==='vi'?'Lưu cấu hình':'Save storage'}}</button></form><p v-if="backupStorageError" role="alert">{{backupStorageError}}</p><button type="button" @click="backupStorageServer=''">{{lang==='vi'?'Đóng':'Close'}}</button></div><h3>{{lang==='vi'?'Phân bổ máy chủ cho khách hàng':'Customer server assignments'}}</h3><label>{{lang==='vi'?'Khách hàng':'Customer'}}<select v-model="serverTenant" :disabled="serverBusy" @change="assignedServers=[];serverRequest('list')"><option value="">—</option><option v-for="t in adminTenants" :key="t.tenantId" :value="t.tenantId">{{t.displayName}} ({{t.tenantId}})</option></select></label><label>Windows Server<select v-model="selectedServer" :disabled="serverBusy"><option value="">—</option><option v-for="s in adminServers" :key="s.serverId" :value="s.serverId">{{s.serverId}}</option></select></label><button :disabled="serverBusy||!serverTenant||!selectedServer" @click="serverRequest('assign',selectedServer)">{{lang==='vi'?'Phân bổ':'Assign'}}</button><ul><li v-for="s in assignedServers" :key="s.serverId">{{s.serverId}} <button :disabled="serverBusy" @click="serverRequest('remove',s.serverId)">{{lang==='vi'?'Gỡ phân bổ':'Remove'}}</button></li></ul><p v-if="serverError" role="alert">{{serverError}}</p></section>
 <section v-if="page==='plans' && principal?.role==='Admin'"><ServicePlans :lang="lang" :token="token" :plans="servicePlans" :busy="planBusy" :error="planError" :request="planRequest" @clear="planError=''" @subscriptions="navigate('subscriptions')"/><h3>member.esc.vn · Product → Plan</h3><p class="notice">{{lang==='vi'?'Chỉ lưu Product ID và Plan mapping. Secret webhook không bao giờ hiển thị trên UI.':'Only Product ID and Plan mapping are stored here. The webhook secret is never exposed in the UI.'}}</p><div class="actions"><button type="button" :disabled="memberMappingBusy" @click="memberMappingRequest(false)">{{lang==='vi'?'Tải mapping':'Load mappings'}}</button></div><form @submit.prevent="memberMappingRequest(true)"><div class="fields"><label>Member Product ID<input v-model="memberProductId" maxlength="64" required></label><label>Service Plan<select v-model="memberPlanId" required><option value="">—</option><option v-for="p in servicePlans" :key="p.planId" :value="p.planId">{{p.planCode}} · {{p.displayName}}</option></select></label><label><input type="checkbox" v-model="memberMappingEnabled">{{lang==='vi'?'Kích hoạt mapping':'Enable mapping'}}</label></div><button :disabled="memberMappingBusy||!memberProductId||!memberPlanId">{{lang==='vi'?'Lưu mapping':'Save mapping'}}</button></form><p v-if="memberMappingError" role="alert">{{memberMappingError}}</p><div class="table-wrap" v-if="memberMappings.length"><table><thead><tr><th>Product ID</th><th>Plan</th><th>Status</th><th></th></tr></thead><tbody><tr v-for="m in memberMappings" :key="m.productId"><td>{{m.productId}}</td><td>{{m.planCode}} · {{m.planName}}</td><td>{{m.enabled?'enabled':'disabled'}}</td><td><button type="button" :disabled="memberMappingBusy" @click="memberMappingRequest(true,m)">{{m.enabled?(lang==='vi'?'Tắt':'Disable'):(lang==='vi'?'Bật':'Enable')}}</button></td></tr></tbody></table></div></section>
 <SubscriptionsPage v-if="page==='subscriptions' && principal && !signInOnly" :key="token" :token="token" :lang="lang"
  :principal="principal" :tenant="tenant" @tenant="tenant=$event" @manage="manageSubscription" @open-site="openSubscriptionSite"/>
 <section v-if="page==='github' && principal"><h2>GitHub Deployment</h2><p class="notice">{{lang==='vi'?'Deploy chỉ checkout repo HTTPS công khai từ github.com. Agent không chạy build script, hook hay submodule. Trước khi copy Agent dừng IIS và giữ bản rollback ngoài vùng FSRM; nếu copy lỗi sẽ khôi phục nội dung cũ.':'Deployment only checks out public HTTPS repositories from github.com. The Agent never runs build scripts, hooks or submodules. IIS is stopped and a rollback copy is kept outside the FSRM quota before files are replaced.'}}</p><div class="fields"><TenantPicker v-model="tenant" :principal="principal" :admin-tenants="adminTenants" :lang="lang"/><label>Website<select v-model="githubSite"><option value="">—</option><option v-for="w in websiteCatalog||[]" :key="w.siteId" :value="w.siteId">{{w.siteName}} · {{w.hostname}}</option></select></label></div><div class="actions"><button type="button" :disabled="websiteBusy||!tenant" @click="loadWebsites">{{lang==='vi'?'Tải website':'Load websites'}}</button><button type="button" :disabled="githubBusy||!githubSite" @click="githubRequest('load')">{{lang==='vi'?'Tải cấu hình':'Load configuration'}}</button></div><form @submit.prevent="githubRequest('save')"><div class="fields"><label>GitHub owner<input v-model="githubOwner" maxlength="100" required></label><label>Repository<input v-model="githubRepo" maxlength="100" required></label><label>Branch<input v-model="githubBranch" maxlength="100" required></label><label><input type="checkbox" v-model="githubEnabled">{{lang==='vi'?'Bật deployment':'Enable deployment'}}</label><label><input type="checkbox" v-model="githubRotateTrigger">{{lang==='vi'?'Tạo lại trigger secret':'Rotate trigger secret'}}</label></div><button :disabled="githubBusy||!githubSite">{{lang==='vi'?'Lưu cấu hình':'Save configuration'}}</button></form><div v-if="githubTriggerToken" class="notice"><strong>{{lang==='vi'?'Trigger token — lưu ngay, không thể xem lại:':'Trigger token — save now, it cannot be shown again:'}}</strong><pre>{{githubTriggerToken}}</pre><p>POST /api/v1/github/deploy/{{githubSite}} · Authorization: Bearer &lt;token&gt; · Idempotency-Key required</p><button type="button" @click="githubTriggerToken=''">{{lang==='vi'?'Đã lưu':'I saved it'}}</button></div><h3>{{lang==='vi'?'Deploy thủ công':'Manual deploy'}}</h3><div class="fields"><label>{{lang==='vi'?'Commit SHA tùy chọn':'Optional commit SHA'}}<input v-model="githubCommit" maxlength="40" placeholder="branch HEAD"></label></div><button type="button" :disabled="githubBusy||!githubView?.config?.enabled" @click="githubRequest('deploy')">{{lang==='vi'?'Deploy ngay':'Deploy now'}}</button><p v-if="githubError" role="alert">{{githubError}}</p><div v-if="githubView?.config" class="notice"><p>https://github.com/{{githubView.config.repoOwner}}/{{githubView.config.repoName}} · {{githubView.config.branchName}}</p><p>{{lang==='vi'?'Commit gần nhất':'Last deployed'}}: <code>{{githubView.config.lastDeployedCommit||'—'}}</code> · {{githubView.config.lastDeployedUtc?new Date(githubView.config.lastDeployedUtc).toLocaleString(lang==='vi'?'vi-VN':'en-US'):'—'}}</p></div><div class="table-wrap" v-if="githubView?.jobs?.length"><table><thead><tr><th>{{lang==='vi'?'Tạo lúc':'Created'}}</th><th>Requested</th><th>Deployed</th><th>Status</th><th>Error</th></tr></thead><tbody><tr v-for="j in githubView.jobs" :key="j.jobId"><td>{{new Date(j.createdUtc).toLocaleString(lang==='vi'?'vi-VN':'en-US')}}</td><td><code>{{j.requestedCommit||'branch HEAD'}}</code></td><td><code>{{j.deployedCommit||'—'}}</code></td><td>{{stateLabel(j.state,lang)}} <button v-if="j.state==='needsAttention'" type="button" :disabled="githubBusy" @click="githubRequest('retry:'+j.jobId)">{{lang==='vi'?'Thử lại':'Retry'}}</button></td><td>{{j.errorCode?explain(j.errorCode,lang)+' · '+j.errorCode:'—'}}</td></tr></tbody></table></div></section>
 <section v-if="page==='migrations' && principal?.role==='Admin'"><h2>Migration Hosting</h2><p class="notice">{{lang==='vi'?'Migration dùng backup đã verified làm nguồn. Website nguồn không bị thay đổi và DNS không tự chuyển; website/DB đích được provision trước rồi mới restore.':'Migration uses a verified backup as source. The source website is untouched and DNS is not switched automatically; target website/databases are provisioned before restore.'}}</p><h3>{{lang==='vi'?'Nguồn':'Source'}}</h3><div class="fields"><label>Tenant<input v-model="migrationSourceTenant" maxlength="128"></label><label>Website<select v-model="migrationSourceSite"><option value="">—</option><option v-for="w in migrationSourceWebsites" :key="w.siteId" :value="w.siteId">{{w.siteName}} · {{w.hostname}}</option></select></label><label>Backup<select v-model="migrationSourceBackup"><option value="">—</option><option v-for="b in migrationSourceBackups" :key="b.backupId" :value="b.backupId">{{new Date(b.createdUtc).toLocaleString(lang==='vi'?'vi-VN':'en-US')}} · {{b.scope}} · {{b.storageProvider}}</option></select></label></div><div class="actions"><button type="button" :disabled="migrationBusy||!migrationSourceTenant" @click="migrationLoadSource">{{migrationSourceSite?(lang==='vi'?'Tải backup':'Load backups'):(lang==='vi'?'Tải website':'Load websites')}}</button></div><h3>{{lang==='vi'?'Đích':'Target'}}</h3><div class="fields"><label>Tenant<input v-model="migrationTargetTenant" maxlength="128"></label><label>Subscription<select v-model="migrationTargetSubscription"><option value="">—</option><option v-for="s in migrationTargetSubscriptions" :key="s.subscriptionId" :value="s.subscriptionId">{{s.displayName}} · {{s.planCode}}</option></select></label><label>Windows Server<select v-model="migrationTargetServer"><option value="">—</option><option v-for="s in migrationTargetServers" :key="s.serverId" :value="s.serverId">{{s.serverId}}</option></select></label><label>{{messages[lang].name}}<input v-model="migrationSiteName" maxlength="63"></label><label>{{messages[lang].host}}<input v-model="migrationHostname" maxlength="253"></label><label>{{messages[lang].port}}<input type="number" min="1" max="65535" v-model.number="migrationPort"></label></div><div class="actions"><button type="button" :disabled="migrationBusy||!migrationTargetTenant" @click="migrationLoadTarget">{{lang==='vi'?'Tải Subscription & Server':'Load subscriptions & servers'}}</button><button type="button" :disabled="migrationBusy||!migrationSourceBackup||!migrationTargetSubscription||!migrationTargetServer||!migrationSiteName||!migrationHostname" @click="migrationRequest('create')">{{lang==='vi'?'Bắt đầu migration':'Start migration'}}</button><button type="button" :disabled="migrationBusy" @click="migrationRequest('advance')">{{lang==='vi'?'Advance coordinator':'Advance coordinator'}}</button><button type="button" :disabled="migrationBusy" @click="migrationRequest('list')">{{lang==='vi'?'Làm mới':'Refresh'}}</button></div><p v-if="migrationError" role="alert">{{migrationError}}</p><div class="table-wrap" v-if="migrations.length"><table><thead><tr><th>{{lang==='vi'?'Tạo lúc':'Created'}}</th><th>{{lang==='vi'?'Nguồn':'Source'}}</th><th>{{lang==='vi'?'Đích':'Target'}}</th><th>Server</th><th>Status</th><th>Error</th></tr></thead><tbody><tr v-for="m in migrations" :key="m.migrationId"><td>{{new Date(m.createdUtc).toLocaleString(lang==='vi'?'vi-VN':'en-US')}}</td><td><code>{{m.sourceSiteId.slice(0,8)}}</code> · <code>{{m.sourceBackupId.slice(0,8)}}</code></td><td>{{m.targetSiteName}} · {{m.targetHostname}}<br><code v-if="m.targetSiteId">{{m.targetSiteId}}</code></td><td>{{m.targetServerId}}</td><td><strong>{{stateLabel(m.state,lang)}}</strong></td><td>{{m.errorCode?explain(m.errorCode,lang)+' · '+m.errorCode:'—'}}<div class="actions"><button v-if="m.state==='awaitingVerification'" :disabled="migrationBusy" @click="migrationRequest('verify',m.migrationId)">{{lang==='vi'?'Xác nhận đã kiểm tra ứng dụng':'Confirm application verification'}}</button><button v-if="m.state==='awaitingVerification'||m.state==='succeeded'" :disabled="migrationBusy" @click="migrationRequest('rollback',m.migrationId)">{{lang==='vi'?'Rollback: dừng đích':'Rollback: stop target'}}</button></div></td></tr></tbody></table></div></section>
 <section v-if="page==='backup' && principal"><h2>{{lang==='vi'?'Backup Manager':'Backup Manager'}}</h2><p class="notice">{{lang==='vi'?'Backup được tạo bởi Windows Agent trên storage root cố định. Files và database đều có SHA-256; restore chỉ được xếp hàng khi backup còn hạn và toàn bộ artifact đã verified.':'Backups are created by the Windows Agent in a fixed storage root. Files and databases have SHA-256 checksums; restore can be queued only while retention is valid and every artifact is verified.'}}</p><div class="fields"><TenantPicker v-model="tenant" :principal="principal" :admin-tenants="adminTenants" :lang="lang"/><label>Website<select v-model="backupSite"><option value="">—</option><option v-for="w in websiteCatalog||[]" :key="w.siteId" :value="w.siteId">{{w.siteName}} · {{w.hostname}}</option></select></label></div><div class="actions"><button type="button" :disabled="websiteBusy||!tenant" @click="loadWebsites">{{lang==='vi'?'Tải website':'Load websites'}}</button><button type="button" :disabled="backupBusy||!backupSite" @click="backupRequest(false)">{{lang==='vi'?'Tải backup':'Load backups'}}</button></div><form @submit.prevent="backupRequest(true)"><div class="fields"><label>{{lang==='vi'?'Phạm vi':'Scope'}}<select v-model="backupScope"><option value="full">{{lang==='vi'?'Full — Files + Databases':'Full — Files + Databases'}}</option><option value="files">Files</option><option value="databases">Databases</option></select></label><label>{{lang==='vi'?'Lưu giữ (ngày)':'Retention (days)'}}<input type="number" min="1" max="90" v-model.number="backupRetentionDays" required></label></div><button :disabled="backupBusy||!backupSite">{{lang==='vi'?'Sao lưu ngay':'Back Up Now'}}</button></form><div v-if="backupManage" data-role="subscription-backup"><h3>{{lang==='vi'?'Sao lưu cả thuê bao':'Back up a whole subscription'}}</h3><p class="notice">{{lang==='vi'?'Tạo một bản sao lưu cho từng website đang hoạt động của thuê bao với phạm vi và thời hạn ở trên. Website đang bận hoặc hết hạn mức sẽ được bỏ qua và báo riêng.':'Queues one backup per active website of the subscription with the scope and retention above. Websites that are busy or over quota are skipped and reported.'}}</p><div class="fields"><label>{{lang==='vi'?'Thuê bao':'Subscription'}}<select v-model="backupSubscription"><option value="">—</option><option v-for="s in subscriptions.filter(x=>x.status==='active')" :key="s.subscriptionId" :value="s.subscriptionId">{{s.displayName||s.planName||s.subscriptionId}}</option></select></label></div><button type="button" :disabled="backupBusy||!backupSubscription||!tenant" @click="backupSubscriptionRequest">{{lang==='vi'?'Sao lưu cả thuê bao':'Back up subscription'}}</button><ul v-if="backupSubResult.length" data-role="subscription-backup-result"><li v-for="o in backupSubResult" :key="o.siteId">{{o.hostname}} — {{outcomeLabel(o.status,lang)}}</li></ul></div><h3>{{lang==='vi'?'Backup định kỳ':'Scheduled Backup'}}</h3><div class="actions"><button type="button" :disabled="backupBusy||!backupSite" @click="backupScheduleRequest(false)">{{lang==='vi'?'Tải lịch':'Load schedule'}}</button></div><form @submit.prevent="backupScheduleRequest(true)"><div class="fields"><label>{{lang==='vi'?'Phạm vi':'Scope'}}<select v-model="backupScheduleScope"><option value="full">Full</option><option value="files">Files</option><option value="databases">Databases</option></select></label><label>{{lang==='vi'?'Chu kỳ':'Cadence'}}<select v-model="backupCadence"><option value="daily">{{lang==='vi'?'Hàng ngày':'Daily'}}</option><option value="weekly">{{lang==='vi'?'Hàng tuần':'Weekly'}}</option></select></label><label v-if="backupCadence==='weekly'">{{lang==='vi'?'Ngày trong tuần':'Day of week'}}<select v-model.number="backupDayOfWeek"><option :value="0">Sun</option><option :value="1">Mon</option><option :value="2">Tue</option><option :value="3">Wed</option><option :value="4">Thu</option><option :value="5">Fri</option><option :value="6">Sat</option></select></label><label>{{lang==='vi'?'Giờ UTC':'UTC time'}}<input type="time" v-model="backupTimeUtc" required></label><label>{{lang==='vi'?'Retention (ngày)':'Retention (days)'}}<input type="number" min="1" max="90" v-model.number="backupScheduleRetention" required></label></div><label><input type="checkbox" v-model="backupScheduleEnabled">{{lang==='vi'?'Bật backup định kỳ':'Enable scheduled backup'}}</label><p v-if="backupNextRunUtc">{{lang==='vi'?'Lần chạy kế tiếp':'Next run'}}: {{new Date(backupNextRunUtc).toLocaleString(lang==='vi'?'vi-VN':'en-US')}} (UTC schedule)</p><button :disabled="backupBusy||!backupSite">{{lang==='vi'?'Lưu lịch':'Save schedule'}}</button></form><p v-if="backupError" role="alert">{{backupError}}</p><div class="table-wrap" v-if="backupList.length"><table><thead><tr><th>{{lang==='vi'?'Thời gian':'Created'}}</th><th>{{lang==='vi'?'Phạm vi':'Scope'}}</th><th>{{lang==='vi'?'Nguồn':'Origin'}}</th><th>{{lang==='vi'?'Backup':'Backup'}}</th><th>Storage</th><th>{{lang==='vi'?'Tác vụ gần nhất':'Latest operation'}}</th><th>{{lang==='vi'?'Lưu đến':'Retain until'}}</th><th>{{lang==='vi'?'Dung lượng':'Size'}}</th><th>SHA-256</th><th>{{lang==='vi'?'Thao tác':'Actions'}}</th></tr></thead><tbody><tr v-for="b in backupList" :key="b.backupId"><td>{{new Date(b.createdUtc).toLocaleString(lang==='vi'?'vi-VN':'en-US')}}</td><td>{{b.scope}}</td><td>{{originLabel(b.origin,lang)}}</td><td>{{isExpiring(b)?(lang==='vi'?'Chờ xóa':'Pending removal'):stateLabel(b.state,lang)}}</td><td>{{b.storageProvider}}</td><td>{{b.lastOperationKind||'—'}} · {{b.lastOperationState||'—'}}<span v-if="b.lastErrorCode"> · {{b.lastErrorCode}}</span></td><td>{{new Date(b.retentionUntilUtc).toLocaleString(lang==='vi'?'vi-VN':'en-US')}}</td><td>{{b.totalSizeBytes==null?'—':(Number(b.totalSizeBytes)/1024/1024).toFixed(1)+' MB'}}</td><td><code>{{b.manifestSha256?b.manifestSha256.slice(0,12)+'…':'—'}}</code></td><td><div class="actions"><button type="button" :disabled="backupBusy" @click="loadBackupItems(b).then(()=>loadBackupExports(b))">{{lang==='vi'?'Chi tiết':'Details'}}</button><button v-if="b.state==='ready'" type="button" :disabled="backupBusy" @click="backupExportRequest(b)">{{lang==='vi'?'Export':'Export'}}</button><button v-if="canRestore(b)" type="button" :disabled="backupBusy||backupSelected!==b.backupId||!restoreConfirm" @click="restoreBackup(b)">{{lang==='vi'?'Khôi phục':'Restore'}}</button><button v-if="canDelete(b,backupManage)" type="button" data-action="delete-backup" :disabled="backupBusy||backupSelected!==b.backupId||!backupDeleteConfirm" @click="deleteBackup(b)">{{lang==='vi'?'Xóa':'Delete'}}</button></div></td></tr></tbody></table></div><div v-if="backupSelected"><h3>{{lang==='vi'?'Artifact của backup':'Backup artifacts'}}</h3><div class="table-wrap"><table><thead><tr><th>{{lang==='vi'?'Loại':'Type'}}</th><th>Engine</th><th>{{lang==='vi'?'Trạng thái':'State'}}</th><th>{{lang==='vi'?'Dung lượng':'Size'}}</th><th>SHA-256</th></tr></thead><tbody><tr v-for="i in backupItems" :key="i.itemId"><td>{{stateLabel(i.kind,lang)}}</td><td>{{i.engine||'—'}}</td><td>{{stateLabel(i.state,lang)}}<span v-if="i.errorCode"> · {{i.errorCode?explain(i.errorCode,lang)+' · '+i.errorCode:'—'}}</span></td><td>{{i.sizeBytes==null?'—':(Number(i.sizeBytes)/1024/1024).toFixed(1)+' MB'}}</td><td><code>{{i.sha256?i.sha256.slice(0,20)+'…':'—'}}</code></td></tr></tbody></table></div><h3>{{lang==='vi'?'Bản export':'Exports'}}</h3><div class="table-wrap" v-if="backupExports.length"><table><thead><tr><th>{{lang==='vi'?'Tạo lúc':'Created'}}</th><th>{{lang==='vi'?'Trạng thái':'State'}}</th><th>{{lang==='vi'?'Hết hạn':'Expires'}}</th><th>{{lang==='vi'?'Dung lượng':'Size'}}</th><th>SHA-256</th><th></th></tr></thead><tbody><tr v-for="e in backupExports" :key="e.exportId"><td>{{new Date(e.createdUtc).toLocaleString(lang==='vi'?'vi-VN':'en-US')}}</td><td>{{stateLabel(e.state,lang)}}<span v-if="e.errorCode"> · {{e.errorCode?explain(e.errorCode,lang)+' · '+e.errorCode:'—'}}</span></td><td>{{new Date(e.expiresUtc).toLocaleString(lang==='vi'?'vi-VN':'en-US')}}</td><td>{{e.sizeBytes==null?'—':(Number(e.sizeBytes)/1024/1024).toFixed(1)+' MB'}}</td><td><code>{{e.sha256?e.sha256.slice(0,16)+'…':'—'}}</code></td><td><button v-if="e.state==='ready'" type="button" :disabled="backupBusy" @click="downloadBackupExport(backupList.find(b=>b.backupId===backupSelected),e)">{{lang==='vi'?'Tải xuống':'Download'}}</button></td></tr></tbody></table></div><label class="notice"><input type="checkbox" v-model="restoreConfirm">{{lang==='vi'?'Tôi xác nhận restore sẽ dừng website trong lúc cutover và có thể gây gián đoạn dịch vụ.':'I confirm restore will stop the website during cutover and may cause service interruption.'}}</label><p v-if="backupManage" class="notice" data-role="safety-note">{{lang==='vi'?'Trước khi khôi phục, hệ thống tự tạo một bản sao lưu an toàn của trạng thái hiện tại (giữ 7 ngày). Khôi phục chỉ bắt đầu khi bản an toàn hoàn tất; nếu bản an toàn lỗi, khôi phục bị hủy và website không bị thay đổi.':'Before restoring, a safety copy of the current state is taken automatically (kept 7 days). The restore starts only once that copy is complete; if it fails, the restore is cancelled and the website is left untouched.'}}</p><label v-if="backupManage" class="notice"><input type="checkbox" v-model="backupDeleteConfirm">{{lang==='vi'?'Tôi xác nhận xóa bản sao lưu đã chọn. Bản sao lưu sẽ hết hạn ngay, không thể khôi phục hay xuất nữa, và tệp sẽ bị xóa khỏi kho lưu trữ.':'I confirm deleting the selected backup. It expires immediately, can no longer be restored or exported, and its files are removed from storage.'}}</label></div><BackupAdmin v-if="principal?.role==='Admin' && !signInOnly" :key="token" :token="token" :lang="lang"/></section>
 <DatabasesPage v-if="page==='databases' && principal" :lang="lang" :hostname="siteHostname(databaseSite)" :databases="databaseList" :engines="databaseEngines" :busy="databaseBusy" :error="databaseError" :credential="databaseCredential" :site-ready="!!databaseSite&&!!tenant" :is-admin="principal.role==='Admin'" v-model:engine="databaseEngine" v-model:quota-mb="databaseQuotaMb" @crumb="navigate" @create="databaseRequest(true)" @reveal="revealDatabaseCredential" @dismiss="databaseCredential=''" @backup="openSite('backup',databaseSite)" @servers="navigate('servers')" @subscription="navigate('subscriptions')"/>
 <section v-if="page==='files' && principal" class="file-manager-panel">
  <FileManager :lang="lang" :scope="websiteCatalog?.some(w=>w.siteId===serviceSite) ? tenant+'/'+serviceSite : ''"
   :hostname="websiteCatalog?.find(w=>w.siteId===serviceSite)?.hostname" :listing="listing" :busy="fileBusy"
   :notice="fileNotice" :error="fileError" :operations="fileOps" :read-path="readPath" :read-text="fileResultText"
   :run-operation="queueFileOp" :cancel-upload="cancelFileUpload" :upload-progress="uploadProgress" :load-history="loadFileOps" :view-result="loadFileResult" @close-preview="readPath='';fileResultText=''">
   <TenantPicker v-model="tenant" :principal="principal" :admin-tenants="adminTenants" :lang="lang"/>
   <button class="file-manager-control" type="button" :disabled="websiteBusy||!tenant" @click="loadWebsites">{{lang==='vi'?'Tải website':'Load websites'}}</button>
   <label>Website<select v-model="serviceSite" :disabled="websiteBusy"><option value="">—</option><option v-for="w in websiteCatalog||[]" :key="w.siteId" :value="w.siteId">{{w.hostname}} · {{w.siteName}}</option></select></label>
   <p v-if="websiteError" class="file-manager-error" role="alert">{{websiteError}}</p>
  </FileManager>
 </section>
 <section v-if="page==='stats' && principal && !signInOnly"><TenantPicker v-model="tenant" :principal="principal" :admin-tenants="adminTenants" :lang="lang"/><StatsLogsPage :key="tenant" :tenant="tenant" :token="token" :subscriptions="subscriptions" :websites="websiteCatalog||[]" :lang="lang"/></section>
 <FtpAccountsPage v-if="page==='transfer' && principal" :lang="lang" :hostname="siteHostname(serviceSite)" :accounts="transferAccess" :busy="transferBusy" :error="transferError" :notice="ftpNotice" :credential="transferCredential" :site-ready="!!serviceSite&&!!tenant" :sites="ftpSites" :site-id="serviceSite" @crumb="navigate" @refresh="transferRequest(false)" @site="switchFtpSite" @create="ftpCreate" @update="ftpUpdate" @bulk="ftpBulk" @save="saveTransferProfile" @reveal="revealFtpCredential" @dismiss="transferCredential=''"/>
 <section v-if="page==='protected' && principal"><h2>{{lang==='vi'?'Thư mục có mật khẩu':'Password-protected directories'}}</h2><div class="fields"><TenantPicker v-model="tenant" :principal="principal" :admin-tenants="adminTenants" :lang="lang"/><label>Website<select v-model="serviceSite"><option value="">—</option><option v-for="w in websiteCatalog||[]" :key="w.siteId" :value="w.siteId">{{w.siteName}} · {{w.hostname}}</option></select></label></div><div class="actions"><button type="button" :disabled="websiteBusy||!tenant" @click="loadWebsites">{{lang==='vi'?'Tải website':'Load websites'}}</button></div><ProtectedDirs v-if="tenant&&serviceSite" :key="'pd'+token+tenant+serviceSite" :token="token" :tenant="tenant" :site-id="serviceSite" :lang="lang"/></section>
 <section v-if="page==='redirects' && principal"><h2>{{lang==='vi'?'Redirect & Trang lỗi':'Redirects & Error Pages'}}</h2><p class="notice">{{lang==='vi'?'Redirect được áp dụng qua IIS URL Rewrite; Custom Error Page phải là file nằm trong Document Root. Chỉ các rule do ESC tạo mới được panel quản lý.':'Redirects use IIS URL Rewrite; a Custom Error Page must be a file inside the Document Root. The panel manages only ESC-owned redirect rules.'}}</p><div class="fields"><TenantPicker v-model="tenant" :principal="principal" :admin-tenants="adminTenants" :lang="lang"/><label>Website<select v-model="serviceSite"><option value="">—</option><option v-for="w in websiteCatalog||[]" :key="w.siteId" :value="w.siteId">{{w.siteName}} · {{w.hostname}}</option></select></label></div><div class="actions"><button type="button" :disabled="websiteBusy||!tenant" @click="loadWebsites">{{lang==='vi'?'Tải website':'Load websites'}}</button><button type="button" :disabled="ruleBusy||!serviceSite" @click="ruleRequest(false)">{{lang==='vi'?'Tải rule':'Load rules'}}</button></div><form @submit.prevent="ruleRequest(true)"><div class="fields"><label>{{lang==='vi'?'Loại':'Type'}}<select v-model="ruleKind" @change="ruleStatus=ruleKind==='redirect'?301:404;ruleSource='/'"><option value="redirect">Redirect</option><option value="errorPage">Custom Error Page</option></select></label><label>{{lang==='vi'?'Đường dẫn nguồn':'Source path'}}<input v-model="ruleSource" maxlength="256" required></label><label>{{ruleKind==='redirect'?(lang==='vi'?'URL/đường dẫn đích':'Target URL/path'):(lang==='vi'?'File trang lỗi':'Error page file')}}<input v-model="ruleTarget" maxlength="2048" required></label><label>HTTP Status<select v-if="ruleKind==='redirect'" v-model.number="ruleStatus"><option :value="301">301</option><option :value="302">302</option><option :value="307">307</option></select><input v-else type="number" min="400" max="599" v-model.number="ruleStatus"></label></div><button :disabled="ruleBusy||!serviceSite">{{lang==='vi'?'Lưu & xếp hàng áp dụng':'Save & queue apply'}}</button></form><p v-if="ruleError" role="alert">{{ruleError}}</p><div class="table-wrap" v-if="httpRules.length"><table><thead><tr><th>{{lang==='vi'?'Loại':'Type'}}</th><th>{{lang==='vi'?'Nguồn':'Source'}}</th><th>{{lang==='vi'?'Đích':'Target'}}</th><th>Status</th></tr></thead><tbody><tr v-for="r in httpRules" :key="r.ruleId"><td>{{stateLabel(r.kind,lang)}}</td><td>{{r.sourcePath}}</td><td>{{r.targetValue}}</td><td>{{r.statusCode}}</td></tr></tbody></table></div></section>
 <section v-if="page==='scheduled' && principal"><h2>Scheduled Tasks</h2><p class="notice">{{lang==='vi'?'Scheduled Tasks được đồng bộ qua Windows Agent dưới tài khoản local riêng của website khi gate lab được bật. HTTP GET và PHP Script là hai action được phép; không hỗ trợ PowerShell/CMD tùy ý và không chạy bằng LocalSystem.':'Scheduled Tasks are synchronized by the Windows Agent under a dedicated per-site local account when the lab gate is enabled. Only HTTP GET and PHP Script actions are allowed; arbitrary PowerShell/CMD and LocalSystem execution are not supported.'}}</p><div class="fields"><TenantPicker v-model="tenant" :principal="principal" :admin-tenants="adminTenants" :lang="lang"/><label>Website<select v-model="serviceSite"><option value="">—</option><option v-for="w in websiteCatalog||[]" :key="w.siteId" :value="w.siteId">{{w.siteName}} · {{w.hostname}}</option></select></label></div><div class="actions"><button type="button" :disabled="websiteBusy||!tenant" @click="loadWebsites">{{lang==='vi'?'Tải website':'Load websites'}}</button><button type="button" :disabled="taskBusy||!serviceSite" @click="taskRequest(false)">{{lang==='vi'?'Tải tác vụ':'Load tasks'}}</button></div><form @submit.prevent="taskRequest(true)"><div class="fields"><label>{{lang==='vi'?'Tên tác vụ':'Task name'}}<input v-model="taskName" maxlength="96" required></label><label>{{lang==='vi'?'Hành động':'Action'}}<select v-model="taskActionKind" @change="taskActionValue='/'"><option value="httpGet">HTTP GET</option><option value="phpScript">PHP Script</option></select></label><label>{{taskActionKind==='httpGet'?(lang==='vi'?'Đường dẫn HTTP':'HTTP path'):(lang==='vi'?'File PHP tương đối':'Relative PHP script')}}<input v-model="taskActionValue" maxlength="512" required></label><label>{{lang==='vi'?'Lịch':'Schedule'}}<select v-model="taskScheduleKind" @change="taskScheduleValue=taskScheduleKind==='daily'?'00:00':taskScheduleKind==='hourly'?'0':'15'"><option value="daily">Daily</option><option value="hourly">Hourly</option><option value="interval">Interval (minutes)</option></select></label><label>{{lang==='vi'?'Giá trị lịch':'Schedule value'}}<input v-model="taskScheduleValue" maxlength="64" required></label></div><label><input type="checkbox" v-model="taskEnabled">{{lang==='vi'?'Trạng thái mong muốn: bật':'Desired state: enabled'}}</label><button :disabled="taskBusy||!serviceSite">{{lang==='vi'?'Lưu cấu hình':'Save definition'}}</button></form><p v-if="taskError" role="alert">{{taskError}}</p><div class="table-wrap" v-if="scheduledTasks.length"><table><thead><tr><th>{{lang==='vi'?'Tên':'Name'}}</th><th>{{lang==='vi'?'Hành động':'Action'}}</th><th>{{lang==='vi'?'Lịch':'Schedule'}}</th><th>{{lang==='vi'?'Mong muốn':'Desired'}}</th></tr></thead><tbody><tr v-for="t in scheduledTasks" :key="t.taskId"><td>{{t.name}}</td><td>{{t.actionKind}} · {{t.actionValue}}</td><td>{{t.scheduleKind}} · {{t.scheduleValue}}</td><td>{{t.enabled?'Enabled':'Disabled'}}</td></tr></tbody></table></div></section>
 <section v-if="page==='websites' && principal"><p v-for="w in planExpiryWarnings(subscriptions)" :key="w.id" data-role="plan-expiry-warning" role="alert" class="warn">{{planExpiryText(w,lang)}}</p><p class="notice">{{lang==='vi'?'Website được tạo bởi Windows Agent sau khi tác vụ hoàn tất. Kiểm tra trạng thái và mở tên miền để xác nhận hoạt động.':'The Windows Agent creates the website when its job completes. Check the status and open the domain to verify availability.'}}</p><div class="site-filter"><TenantPicker v-model="tenant" :principal="principal" :admin-tenants="adminTenants" :lang="lang"/><button type="button" :disabled="websiteBusy||!tenant" @click="loadWebsites">{{lang==='vi'?'Tải danh mục website và máy chủ':'Load websites and servers'}}</button><a href="#new-website">＋ {{lang==='vi'?'Thêm website':'Add website'}}</a></div><p v-if="websiteError"  role="alert">{{websiteError}}</p><SiteCards v-if="websiteCatalog" :key="tenant" :sites="websiteCatalog" :lang="lang" :busy="websiteBusy||settingsBusy||domainBusy||sslBusy||operationBusy" @action="siteAction">
 <template #controls="{w,activate}"><div class="actions"><button type="button" :disabled="operationBusy||w.jobState!=='succeeded'||!!w.deprovisionedUtc" @click="activate('operation');websiteOperation(w.siteId,'start')">Start</button><button type="button" :disabled="operationBusy||w.jobState!=='succeeded'||!!w.deprovisionedUtc" @click="activate('operation');websiteOperation(w.siteId,'stop')">Stop</button><button type="button" :disabled="operationBusy||w.jobState!=='succeeded'||!!w.deprovisionedUtc" @click="activate('operation');websiteOperation(w.siteId,'restart')">Restart</button><button type="button" :disabled="operationBusy||w.jobState!=='succeeded'||!!w.deprovisionedUtc" @click="activate('operation');websiteOperation(w.siteId,'removeIis')">{{lang==='vi'?'Gỡ khỏi IIS':'Remove from IIS'}}</button><button type="button" :disabled="operationBusy" @click="activate('operation');websiteOperation(w.siteId)">{{lang==='vi'?'Lịch sử':'History'}}</button><button v-if="w.deprovisionedUtc" type="button" :disabled="retentionBusy" @click="activate('retention');retentionRequest(w.siteId)">{{lang==='vi'?'Lưu giữ / Khôi phục':'Retention / Restore'}}</button></div></template>
 <template #default="{w,tool}">
 <UsagePanel v-if="tool==='stats'" :token="token" :tenant="tenant" :subscriptions="subscriptions" :lang="lang"/>
 <div v-if="retentionSite===w.siteId && tool==='retention'"><h3>{{lang==='vi'?'Lưu giữ dữ liệu':'Data retention'}} · {{websiteCatalog?.find(w=>w.siteId===retentionSite)?.siteName||retentionSite}}</h3><p class="notice">{{lang==='vi'?'Các yêu cầu khôi phục và purge chỉ ghi vào hàng chờ xem xét; CHƯA thực thi khôi phục hoặc xóa dữ liệu. Purge cần hai quản trị viên khác nhau và hết thời hạn lưu giữ.':'Restore and purge requests are for manual review only; NO files or databases are restored or deleted. Purge requires two different administrators and an expired retention period.'}}</p><p v-if="retentionView">State: <strong>{{stateLabel(retentionView.state,lang)}}</strong> · {{lang==='vi'?'Giữ đến':'Retain until'}} {{new Date(retentionView.retainUntilUtc).toLocaleString(lang==='vi'?'vi-VN':'en-US')}}</p><div v-if="retentionPreflight" class="notice"><p><strong>{{lang==='vi'?'Kiểm tra an toàn (chỉ đọc)':'Safety preflight (read only)'}}</strong> · {{retentionPreflight.readyForManualReview?(lang==='vi'?'Sẵn sàng xem xét':'Ready for review'):(lang==='vi'?'Còn điều kiện chưa xác minh':'Checks still pending')}}</p><p>{{lang==='vi'?'Backup có metadata hợp lệ':'Backup metadata candidate'}}: {{retentionPreflight.candidateBackupId||'—'}} · {{lang==='vi'?'Tác vụ website đang mở':'Open website operations'}}: {{retentionPreflight.activeWebsiteOperations}} · {{lang==='vi'?'Tác vụ backup đang mở':'Open backup operations'}}: {{retentionPreflight.activeBackupOperations}}</p><p v-if="retentionPreflight.blockers?.length">{{lang==='vi'?'Chưa đạt':'Blockers'}}: {{retentionPreflight.blockers.join(', ')}}</p><p>{{lang==='vi'?'Lưu ý: metadata chưa chứng minh file backup thực tế hợp lệ.':'Metadata alone does not verify backup artifact bytes.'}}</p></div><p v-if="retentionError" role="alert">{{retentionError}}</p><div class="actions"><button type="button" :disabled="retentionBusy" @click="retentionRequest(retentionSite,'reactivate')">{{lang==='vi'?'Yêu cầu khôi phục':'Request reactivation'}}</button><button v-if="principal?.role==='Admin'" type="button" :disabled="retentionBusy" @click="retentionRequest(retentionSite,'request-purge')">{{lang==='vi'?'Yêu cầu purge':'Request purge'}}</button><button v-if="principal?.role==='Admin'" type="button" :disabled="retentionBusy" @click="retentionRequest(retentionSite,'approve-purge')">{{lang==='vi'?'Duyệt purge (người thứ hai)':'Approve purge (second admin)'}}</button><button v-if="principal?.role==='Admin'" type="button" :disabled="retentionBusy" @click="retentionRequest(retentionSite,'cancel-purge')">{{lang==='vi'?'Hủy purge':'Cancel purge'}}</button><button type="button" @click="retentionSite='';retentionView=null;retentionPreflight=null;retentionError=''">{{lang==='vi'?'Đóng':'Close'}}</button></div></div><div v-if="sslSite===w.siteId && tool==='ssl'"><h3>{{lang==='vi'?'SSL tự động':'Automatic SSL'}} · {{websiteCatalog?.find(w=>w.siteId===sslSite)?.siteName||sslSite}}</h3><p class="notice">{{lang==='vi'?'Chế độ này tạo và gia hạn yêu cầu ACME HTTP-01. Việc phát hành/cài chứng chỉ chỉ chạy khi worker ACME riêng được cấu hình; không coi trạng thái queued là đã có HTTPS.':'This enables ACME HTTP-01 order and renewal scheduling. Certificate issuance/installation requires the separate ACME worker; queued does not mean HTTPS is active.'}}</p><div class="actions"><button type="button" :disabled="sslBusy" @click="sslSettings(sslSite,true)">{{lang==='vi'?'Bật tự động':'Enable automatic'}}</button><button type="button" :disabled="sslBusy" @click="sslSettings(sslSite,false)">{{lang==='vi'?'Tắt tự động':'Disable automatic'}}</button><button type="button" :disabled="sslBusy" @click="sslSite='';sslView=null;sslError=''">{{lang==='vi'?'Đóng':'Close'}}</button></div><p v-if="sslError" role="alert">{{sslError}}</p><div v-if="sslView"><p>{{lang==='vi'?'Chế độ':'Mode'}}: <strong>{{sslView.policy.mode}}</strong> · {{lang==='vi'?'Gia hạn trước':'Renew before'}} {{sslView.policy.renewBeforeDays}} days</p><p v-if="expiryWarning(sslView.orders)" data-role="ssl-expiry-warning" role="alert" class="warn"><strong>{{expiryWarningText(expiryWarning(sslView.orders),lang)}}</strong> {{sslView.policy.mode==='automatic'?(lang==='vi'?'Tự gia hạn đang bật.':'Auto-renew is on.'):(lang==='vi'?'Tự gia hạn đang tắt: hãy bật SSL tự động hoặc liên hệ quản trị viên.':'Auto-renew is off: enable automatic SSL or contact your administrator.')}}</p><p data-role="ssl-expiry" v-if="sslView.orders?.some(o=>o.state==='issued'&&o.notAfterUtc)">{{lang==='vi'?'Chứng chỉ hiện tại hết hạn':'Current certificate expires'}}: <strong>{{new Date(sslView.orders.filter(o=>o.state==='issued'&&o.notAfterUtc).map(o=>o.notAfterUtc).sort().pop()).toLocaleDateString(lang==='vi'?'vi-VN':'en-US')}}</strong> · {{lang==='vi'?'Tự gia hạn':'Auto-renew'}}: {{sslView.policy.mode==='automatic'?(lang==='vi'?'Bật':'On'):(lang==='vi'?'Tắt':'Off')}}</p>
<DnsHints v-if="sslView&&sslSite===w.siteId" :key="'dns-hints'+w.siteId" :token="token" :tenant="tenant" :site-id="w.siteId" :lang="lang"/><SslUploadForm v-if="sslView&&sslSite===w.siteId" :key="'ssl-upload'+w.siteId" :token="token" :tenant="tenant" :site-id="w.siteId" :lang="lang"/><div v-if="httpsRedirect" data-role="https-redirect"><p>{{lang==='vi'?'Chuyển hướng HTTP sang HTTPS':'Redirect HTTP to HTTPS'}}: <strong>{{httpsRedirect.enabled?(lang==='vi'?'Bật':'On'):(lang==='vi'?'Tắt':'Off')}}</strong></p><p v-if="!httpsRedirect.available" class="notice">{{lang==='vi'?'Tính năng này đang tắt trên máy chủ panel (cần quản trị viên bật). Chỉ có thể tắt chuyển hướng đã bật.':'This feature is switched off on the panel server (an administrator must enable it). An already enabled redirect can still be turned off.'}}</p><div class="actions"><button type="button" :disabled="httpsRedirectBusy||httpsRedirect.enabled||!httpsRedirect.available" @click="toggleHttpsRedirect(sslSite,true)">{{lang==='vi'?'Bật chuyển hướng HTTPS':'Enable HTTPS redirect'}}</button><button type="button" :disabled="httpsRedirectBusy||!httpsRedirect.enabled" @click="toggleHttpsRedirect(sslSite,false)">{{lang==='vi'?'Tắt chuyển hướng':'Disable redirect'}}</button></div><p v-if="httpsRedirectError" role="alert">{{httpsRedirectError}}</p></div><div class="table-wrap" v-if="sslView.orders?.length"><table><thead><tr><th>Hostname</th><th>Provider</th><th>{{lang==='vi'?'Trạng thái':'State'}}</th><th>{{lang==='vi'?'Hết hạn':'Expires'}}</th><th>{{lang==='vi'?'Lỗi gần nhất':'Last error'}}</th></tr></thead><tbody><tr v-for="o in sslView.orders" :key="o.orderId"><td>{{o.hostname}}</td><td>{{o.provider}} · staging</td><td>{{stateLabel(o.state,lang)}}</td><td>{{o.notAfterUtc?new Date(o.notAfterUtc).toLocaleString(lang==='vi'?'vi-VN':'en-US'):'—'}}</td><td>{{o.lastErrorCode||'—'}}</td></tr></tbody></table></div></div></div><div v-if="settingsSite===w.siteId && tool==='settings'"><h3>Hosting Settings · {{websiteCatalog?.find(w=>w.siteId===settingsSite)?.siteName||settingsSite}}</h3><p class="notice">{{lang==='vi'?'Document Root chỉ là đường dẫn tương đối bên trong vùng website. CPU là giới hạn IIS; RAM là ngưỡng recycle private memory, không phải hard cap. PHP phải được Admin cài và đăng ký FastCGI trên server trước.':'Document Root is relative to the isolated site root. CPU is an IIS limit; RAM is the private-memory recycle threshold, not a hard cap. PHP must be preinstalled and registered with IIS FastCGI by an administrator.'}}</p><form @submit.prevent="hostingSettings(settingsSite,true)"><div class="fields"><label>Document Root<input v-model="documentRoot" maxlength="240" placeholder="."></label><label>{{lang==='vi'?'Runtime':'Runtime'}}<select v-model="runtimeKind" @change="runtimeVersion=''"><option value="static">Static / No Managed Code</option><option v-if="runtimeOptions.some(r=>r.kind==='php')" value="php">PHP FastCGI</option><option v-if="runtimeOptions.some(r=>r.kind==='aspnet48')" value="aspnet48">ASP.NET 4.8</option><option v-if="runtimeOptions.some(r=>r.kind==='aspnetcore')" value="aspnetcore">ASP.NET Core</option></select></label><label v-if="runtimeKind==='php'">PHP Version<select v-model="runtimeVersion" required><option value="">—</option><option v-for="r in runtimeOptions.filter(x=>x.kind==='php')" :key="r.version" :value="r.version">{{r.version}}</option></select></label><label>{{lang==='vi'?'Giới hạn CPU (%)':'CPU limit (%)'}}<input type="number" min="0" max="100" v-model.number="cpuLimitPercent"></label><label>{{lang==='vi'?'Ngưỡng recycle private memory (MB)':'Private memory recycle threshold (MB)'}}<input type="number" min="0" max="32768" v-model.number="privateMemoryMb"></label></div><div class="actions"><button :disabled="settingsBusy">{{lang==='vi'?'Lưu & xếp hàng áp dụng':'Save & queue apply'}}</button><button type="button" :disabled="settingsBusy" @click="resetSettings">{{lang==='vi'?'Đóng':'Close'}}</button></div></form><p v-if="settingsError" role="alert">{{settingsError}}</p></div><div v-if="operationSite===w.siteId && tool==='operation'"><h3>{{lang==='vi'?'Thao tác IIS':'IIS operations'}} · {{websiteCatalog?.find(w=>w.siteId===operationSite)?.siteName||operationSite}}</h3><p v-if="operationError" role="alert">{{operationError}}</p><div v-if="operations" class="table-wrap"><table><thead><tr><th>{{lang==='vi'?'Thời gian':'Time'}}</th><th>{{lang==='vi'?'Thao tác':'Operation'}}</th><th>{{lang==='vi'?'Trạng thái':'State'}}</th></tr></thead><tbody><tr v-for="o in operations" :key="o.operationId"><td>{{new Date(o.createdUtc).toLocaleString(lang==='vi'?'vi-VN':'en-US')}}</td><td>{{stateLabel(o.kind,lang)}}</td><td>{{o.leaseExpired?messages[lang].expired:o.state}}</td></tr></tbody></table></div><button type="button" :disabled="operationBusy" @click="resetOperations">{{lang==='vi'?'Đóng':'Close'}}</button></div><div v-if="domainSite===w.siteId && tool==='domain'"><h3>{{lang==='vi'?'Tên miền của website':'Website domains'}} · {{websiteCatalog?.find(w=>w.siteId===domainSite)?.siteName||domainSite}}</h3><p class="notice">{{lang==='vi'?'Chỉ đăng ký hostname. Chưa tạo DNS hoặc binding IIS. Subdomain dùng chung website hiện tại.':'Hostname reservation only. DNS and IIS bindings are not applied. Subdomains share the selected website.'}}</p><form @submit.prevent="domainRequest(domainSite,true)"><div class="fields"><label>{{lang==='vi'?'Tên miền đầy đủ':'Full hostname'}}<input v-model="domainHost" maxlength="253" required></label><label>{{lang==='vi'?'Loại tên miền':'Domain type'}}<select v-model="domainKind"><option value="subdomain">Subdomain</option><option value="alias">Domain Alias</option></select></label></div><div class="actions"><button :disabled="domainBusy">{{lang==='vi'?'Đăng ký tên miền':'Reserve domain'}}</button><button type="button" :disabled="domainBusy" @click="domainRequest(domainSite)">{{lang==='vi'?'Làm mới':'Refresh'}}</button><button type="button" :disabled="domainBusy" @click="resetDomains">{{lang==='vi'?'Đóng':'Close'}}</button></div></form><p v-if="domainError" role="alert">{{domainError}}</p><div v-if="domains" class="table-wrap"><table><thead><tr><th>Hostname</th><th>{{lang==='vi'?'Loại':'Type'}}</th><th>{{lang==='vi'?'Trạng thái':'Status'}}</th></tr></thead><tbody><tr v-for="d in domains" :key="d.domainId"><td>{{d.hostname}}</td><td>{{stateLabel(d.kind,lang)}}</td><td>{{d.bindingState==='pending'?(lang==='vi'?'Chờ cấu hình IIS':'Pending IIS binding'):(lang==='vi'?'Xem tác vụ website':'See website job')}}</td></tr></tbody></table></div></div>
 </template></SiteCards><h3 id="new-website" tabindex="-1">{{lang==='vi'?'Thêm website và tên miền':'Add website and domain'}}</h3><p class="notice">{{lang==='vi'?'Website được tạo trong gói hosting của bạn. Tài khoản FTPS và cổng được giữ sẵn tự động; cần chứng chỉ TLS của tên miền trước khi kích hoạt.':'The website is created in your hosting plan. An FTPS login and port are reserved automatically; the domain needs a TLS certificate before activation.'}}</p><form @submit.prevent="enqueue"><div class="fields"><label>{{lang==='vi'?'Gói hosting':'Hosting plan'}}<select v-model="selectedSubscription" :disabled="websiteBusy" required><option value="">—</option><option v-for="s in subscriptions.filter(x=>x.status==='active')" :key="s.subscriptionId" :value="s.subscriptionId">{{s.displayName}} · {{s.planCode}} ({{s.websiteCount}})</option></select></label><label>{{lang==='vi'?'Tên miền':'Domain name'}}<input v-model="hostname" placeholder="example.com" maxlength="253" required></label><label>{{lang==='vi'?'Tên website':'Website name'}}<input v-model="name" pattern="[a-zA-Z0-9][a-zA-Z0-9_-]{0,62}" maxlength="63" required></label></div><details><summary>{{lang==='vi'?'Tùy chọn máy chủ':'Server options'}}</summary><div class="fields"><label>{{messages[lang].server}}<select v-model="server" :disabled="websiteBusy"><option value="">—</option><option value="auto">{{lang==='vi'?'Tự động theo gói':'Automatic placement'}}</option><option v-for="s in websiteServers" :key="s.serverId" :value="s.serverId" :disabled="!s.enabled">{{s.serverId}}</option></select></label><label>{{messages[lang].port}}<input type="number" min="1" max="65535" v-model.number="port"></label></div></details><div class="actions"><button :disabled="!token||!server||!selectedSubscription||websiteBusy">{{lang==='vi'?'Tạo website':'Create website'}}</button><button type="button" @click="validate">{{messages[lang].check}}</button><button type="button" :disabled="!token" @click="loadJobs">{{messages[lang].refresh}}</button><button v-if="principal && principal.role==='Admin'" type="button" @click="loadServerMetrics">{{messages[lang].loadAgent}}</button></div></form><p v-if="!subscriptions.some(x=>x.status==='active')" class="notice">{{lang==='vi'?'Chưa có gói hosting đang hoạt động. Liên hệ quản trị viên để được cấp gói.':'No active hosting plan. Ask an administrator to assign one.'}}</p><div v-if="serverMetrics"><h3>{{messages[lang].agentMetrics}}</h3><p>{{messages[lang].received}}: {{serverMetrics.receivedUtc}}</p><p>{{serverMetrics.snapshot.host.machineName}}</p><p v-if="serverMetrics.snapshot.host.cpuPercent !== null">CPU: {{serverMetrics.snapshot.host.cpuPercent}}%</p><p v-if="serverMetrics.snapshot.host.memory">{{messages[lang].memory}}: {{gib(serverMetrics.snapshot.host.memory.availableBytes)}} / {{gib(serverMetrics.snapshot.host.memory.totalBytes)}}</p><p v-for="service in serverMetrics.snapshot.services" :key="service.name">{{service.name}}: {{stateLabel(service.state,lang)}}</p><p v-for="disk in serverMetrics.snapshot.host.disks" :key="disk.name">{{disk.name}} — {{messages[lang].disk}}: {{gib(disk.availableBytes)}} / {{gib(disk.totalBytes)}}</p></div><pre v-if="result" aria-live="polite">{{result}}</pre><h3>{{lang==='vi'?'Lịch sử tác vụ':'Job history'}}</h3><p v-if="jobs && jobs.length===0">{{messages[lang].noJobs}}</p><ul v-if="jobs"><li v-for="job in jobs" :key="job.jobId">{{job.siteName}} · {{job.hostname}} · {{job.serverId}} · {{job.leaseExpired ? messages[lang].expired : job.state}}</li></ul></section></div></div></main>`
}).mount('#app');
