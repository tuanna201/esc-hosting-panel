import ToolFrame from './ToolFrame.js';
import {matches,pageOf} from './pleskPage.js';
import {stateLabel} from './feedback.js';
// Plesk-style "Redirects & error pages" for one website. Uses only the existing list/create http-rules API;
// the panel can create rules but has no delete/edit API, so the list has no row actions.
export const REDIRECT_CODES=[301,302,307];
export const defaultStatus=kind=>kind==='redirect'?301:404;
export function filterRules(rules,tab,query){
 return (rules||[]).filter(r=>(!tab||r.kind===tab)&&(matches(r.sourcePath,query)||matches(r.targetValue,query)));
}
// Light client-side check only; the server stays authoritative.
export function ruleProblem(kind,source,target,status,lang){
 const vi=lang==='vi',s=String(source||'').trim(),t=String(target||'').trim(),n=Number(status);
 if(!s.startsWith('/'))return vi?'Đường dẫn nguồn phải bắt đầu bằng "/".':'The source path must start with "/".';
 if(!t)return vi?'Chưa nhập đích.':'Enter a target.';
 if(kind==='redirect'&&!REDIRECT_CODES.includes(n))return vi?'Mã chuyển hướng phải là 301, 302 hoặc 307.':'Redirect status must be 301, 302 or 307.';
 if(kind!=='redirect'&&!(Number.isInteger(n)&&n>=400&&n<=599))return vi?'Mã trang lỗi phải từ 400 đến 599.':'Error page status must be 400–599.';
 return '';
}
export default {
 components:{ToolFrame},
 props:{lang:String,hostname:String,rules:{type:Array,default:()=>[]},busy:Boolean,error:String,siteReady:Boolean,siteId:String},
 emits:['crumb','load','save'],
 data(){return {tab:'redirect',query:'',adding:false,size:25,pageNo:0,formError:'',form:{source:'/',target:'',status:301}};},
 computed:{
  vi(){return this.lang==='vi';},
  filtered(){return filterRules(this.rules,this.tab,this.query);},
  view(){return pageOf(this.filtered,this.size,this.pageNo);},
  counts(){return {redirect:filterRules(this.rules,'redirect','').length,errorPage:filterRules(this.rules,'errorPage','').length};}
 },
 watch:{siteReady(v){if(v)this.$emit('load');},siteId(){if(this.siteReady)this.$emit('load');},tab(){this.pageNo=0;this.adding=false;}},
 mounted(){if(this.siteReady)this.$emit('load');},
 methods:{
  t(a,b){return this.vi?a:b;},stateLabel,
  openAdd(){this.form={source:'/',target:'',status:defaultStatus(this.tab)};this.formError='';this.adding=true;},
  submit(){
   const f=this.form,p=ruleProblem(this.tab,f.source,f.target,f.status,this.lang);
   if(p){this.formError=p;return;}
   this.$emit('save',{kind:this.tab,source:f.source.trim(),target:f.target.trim(),status:Number(f.status)});
   this.adding=false;
  }
 },
 template:`<section class="plesk-tool-page redirects-page">
 <ToolFrame :lang="lang" :hostname="hostname" :title="t('Chuyển hướng & Trang lỗi','Redirects & Error Pages')" :current="t('Chuyển hướng','Redirects')" :intro="t('Chuyển hướng áp dụng qua IIS URL Rewrite; trang lỗi tùy chỉnh phải là tệp nằm trong Document Root. Panel chỉ quản lý các rule do ESC tạo.','Redirects use IIS URL Rewrite; a custom error page must be a file inside the Document Root. The panel manages only ESC-owned rules.')" @crumb="$emit('crumb',$event)"><slot name="controls"/></ToolFrame>
 <p v-if="!siteReady" class="notice" role="status">{{t('Chọn khách hàng và website để xem các rule.','Pick a customer and a website to see its rules.')}}</p>
 <div class="plesk-tabs"><div role="tablist"><button type="button" role="tab" data-tab="redirect" :aria-selected="tab==='redirect'" :class="{active:tab==='redirect'}" @click="tab='redirect'">{{t('Chuyển hướng','Redirects')}} ({{counts.redirect}})</button><button type="button" role="tab" data-tab="errorPage" :aria-selected="tab==='errorPage'" :class="{active:tab==='errorPage'}" @click="tab='errorPage'">{{t('Trang lỗi tùy chỉnh','Custom error pages')}} ({{counts.errorPage}})</button></div></div>
 <div class="plesk-toolbar" role="toolbar">
  <button type="button" class="primary-button" :disabled="busy||!siteReady" @click="openAdd">+ {{tab==='redirect'?t('Thêm chuyển hướng','Add redirect'):t('Thêm trang lỗi','Add error page')}}</button>
  <button type="button" class="language" :disabled="busy||!siteReady" @click="$emit('load')">{{t('Làm mới','Refresh')}}</button>
  <label class="plesk-search"><span class="sr-only">{{t('Tìm','Search')}}</span><input v-model="query" type="search" maxlength="64" :placeholder="t('Tìm đường dẫn hoặc đích…','Search path or target…')" @input="pageNo=0"></label></div>
 <form v-if="adding" class="plesk-add" @submit.prevent="submit" data-role="rule-form"><div class="fields">
  <label>{{t('Đường dẫn nguồn','Source path')}}<input v-model="form.source" maxlength="256" required></label>
  <label>{{tab==='redirect'?t('URL/đường dẫn đích','Target URL/path'):t('Tệp trang lỗi (trong Document Root)','Error page file (inside the Document Root)')}}<input v-model="form.target" maxlength="2048" required></label>
  <label>HTTP Status<select v-if="tab==='redirect'" v-model.number="form.status"><option :value="301">301 {{t('(vĩnh viễn)','(permanent)')}}</option><option :value="302">302 {{t('(tạm thời)','(temporary)')}}</option><option :value="307">307</option></select><input v-else type="number" min="400" max="599" v-model.number="form.status"></label></div>
  <p v-if="formError" role="alert">{{formError}}</p>
  <div class="actions"><button :disabled="busy">{{t('Lưu & xếp hàng áp dụng','Save & queue apply')}}</button><button type="button" class="language" @click="adding=false">{{t('Hủy','Cancel')}}</button></div></form>
 <p v-if="error" role="alert">{{error}}</p>
 <p class="plesk-total">{{t('Tổng cộng','Total')}} {{filtered.length}} {{t('mục','items')}}</p>
 <div class="table-wrap customer-table" v-if="view.rows.length"><table><thead><tr><th>{{t('Nguồn','Source')}}</th><th>{{t('Đích','Target')}}</th><th>Status</th></tr></thead>
  <tbody><tr v-for="r in view.rows" :key="r.ruleId"><td><code>{{r.sourcePath}}</code></td><td>{{r.targetValue}}</td><td>{{r.statusCode}}</td></tr></tbody></table></div>
 <p v-else-if="siteReady&&!busy">{{tab==='redirect'?t('Chưa có chuyển hướng.','No redirects yet.'):t('Chưa có trang lỗi tùy chỉnh.','No custom error pages yet.')}}</p>
 <div v-if="filtered.length>10" class="domain-pagination"><label>{{t('Số mục mỗi trang','Items per page')}}<select v-model="size" @change="pageNo=0"><option :value="10">10</option><option :value="25">25</option><option :value="100">100</option><option value="all">{{t('Tất cả','All')}}</option></select></label>
  <button type="button" class="language" :disabled="view.page===0" @click="pageNo=view.page-1">{{t('Trước','Previous')}}</button><span>{{view.page+1}}/{{view.pageCount}}</span><button type="button" class="language" :disabled="view.page+1>=view.pageCount" @click="pageNo=view.page+1">{{t('Sau','Next')}}</button></div>
 </section>`
};
