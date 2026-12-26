import {Globe,Folder,Database,Archive,ShieldCheck,Settings,ChartColumn,Clock,GitBranch,Cable,CornerUpRight,Lock,Users} from 'lucide-vue-next';

// Plesk-style tool tiles (boxed icon + label) shared by the Websites & Domains list and the subscription detail.
// Pure data plus a thin template: it only emits "pick"; the parent decides what a tool does.
export const toolIcons={files:Folder,databases:Database,ssl:ShieldCheck,settings:Settings,domains:Globe,domain:Globe,backup:Archive,transfer:Cable,
 scheduled:Clock,redirects:CornerUpRight,protected:Lock,github:GitBranch,stats:ChartColumn,users:Users};
export function tileItems(tools,{disabledIds=[],chosenId='',lang='vi'}={}){
 const vi=lang==='vi';
 return (tools||[]).map(t=>{
  const [id,a,b,c]=Array.isArray(t)?t:[t.id,t.vi,t.en];
  // The websites list passes [id, icon, vi, en]; the subscription detail passes [id, vi, en].
  const hasIcon=typeof a==='object'&&a!==null&&!Array.isArray(a)||typeof a==='function';
  const vn=hasIcon?b:a,en=hasIcon?c:b;
  return {id,icon:hasIcon?a:toolIcons[id]||Folder,label:vi?vn:(en||vn),disabled:disabledIds.includes(id),chosen:chosenId===id};
 });
}
export default {
 props:{tools:{type:Array,default:()=>[]},lang:String,disabledIds:{type:Array,default:()=>[]},chosenId:String,busy:Boolean},
 emits:['pick'],
 computed:{items(){return tileItems(this.tools,{disabledIds:this.disabledIds,chosenId:this.chosenId,lang:this.lang});}},
 template:`<div class="plesk-tiles site-tiles" role="group" :aria-label="lang==='vi'?'Công cụ':'Tools'">
 <button v-for="i in items" :key="i.id" type="button" class="tile" :data-tool="i.id" :class="{chosen:i.chosen}" :disabled="busy||i.disabled" :aria-pressed="i.chosen" @click="$emit('pick',i.id)">
 <span class="tile-icon"><component :is="i.icon" :size="22"/></span><span class="tile-label">{{i.label}}</span></button></div>`
};
