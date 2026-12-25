import UsagePanel from './UsagePanel.js';
import {ref} from 'vue';
// Customer "Statistics & Logs" page. Statistics reuse the per-subscription usage API; logs are an honest placeholder until the Agent can read IIS logs.
export default {
 components:{UsagePanel},
 props:{tenant:String,token:String,subscriptions:Array,websites:Array,lang:String},
 setup(){return {tab:ref('stats')};},
 template:`<section class="stats-logs" data-page="stats">
 <div class="actions" role="tablist"><button type="button" role="tab" data-tab="stats" :aria-selected="tab==='stats'" :class="{language:tab!=='stats'}" @click="tab='stats'">{{lang==='vi'?'Thống kê':'Statistics'}}</button><button type="button" role="tab" data-tab="logs" :aria-selected="tab==='logs'" :class="{language:tab!=='logs'}" @click="tab='logs'">{{lang==='vi'?'Nhật ký':'Logs'}}</button></div>
 <div v-if="tab==='stats'" role="tabpanel">
  <p v-if="!tenant" class="notice">{{lang==='vi'?'Chưa có tài khoản hosting được chọn.':'No hosting account selected.'}}</p>
  <UsagePanel v-else :token="token" :tenant="tenant" :subscriptions="subscriptions||[]" :lang="lang" detailed/>
  <h3>{{lang==='vi'?'Website trong gói':'Websites in plan'}}</h3>
  <p v-if="!(websites||[]).length" class="notice">{{lang==='vi'?'Chưa có website.':'No websites yet.'}}</p>
  <ul v-else><li v-for="w in websites" :key="w.siteId">{{w.hostname}} · {{w.siteName}}</li></ul>
 </div>
 <div v-else role="tabpanel" data-role="logs-note"><p class="notice" role="status">{{lang==='vi'?'Nhật ký truy cập và nhật ký lỗi IIS chưa khả dụng: Windows Agent chưa có thao tác đọc log an toàn theo từng website. Khi có, trang này sẽ liệt kê log truy cập, log lỗi và cho tải về, chỉ trong phạm vi website của bạn.':'IIS access and error logs are not available yet: the Windows Agent has no safe per-website log read action. Once available, this tab will list access and error logs and allow download, limited to your own websites.'}}</p></div>
</section>`
};
