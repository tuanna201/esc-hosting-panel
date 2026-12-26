import {crumbs} from './pleskPage.js';
// Shared Plesk-style page header for tool pages: breadcrumb, title, short description and a slot for the
// page's own controls (customer picker, domain switcher, primary action). No network access, no state.
export default {
 props:{lang:String,hostname:String,title:String,intro:String,current:String},
 emits:['crumb'],
 computed:{
  path(){return crumbs(this.hostname,this.lang,this.current,!this.hostname);}
 },
 template:`<header class="plesk-frame">
 <nav class="plesk-crumbs" :aria-label="lang==='vi'?'Đường dẫn':'Breadcrumb'"><template v-for="(c,i) in path" :key="i"><a v-if="i<path.length-1" href="#" @click.prevent="$emit('crumb',c.page)">{{c.label}}</a><span v-else aria-current="page">{{c.label}}</span><span v-if="i<path.length-1" aria-hidden="true"> › </span></template></nav>
 <h2 v-if="title">{{title}}<template v-if="hostname"> — {{hostname}}</template></h2>
 <p v-if="intro" class="plesk-intro">{{intro}}</p>
 <div class="plesk-frame-controls"><slot/></div></header>`
};
