import {ref,watch} from 'vue';

export default {
 props:['server','token','lang'],
 setup(props){
  const bars=ref([]), state=ref('idle');
  let controller;
  watch(()=>[props.server,props.token],(_,__,cleanup)=>{
   bars.value=[]; state.value='idle';
   cleanup(()=>controller?.abort());
  },{immediate:true});
  async function load(){
   controller=new AbortController();
   const {signal}=controller;
   state.value='loading';
   try {
    const response=await fetch('/api/v1/admin/servers/'+encodeURIComponent(props.server)+'/history?hours=24',{
     signal,cache:'no-store',headers:{Authorization:'Bearer '+props.token}
    });
    if(!response.ok)throw Error();
    const samples=await response.json();
    if(signal.aborted)return;
    const now=Date.now(), peaks=Array(96).fill(null);
    for(const sample of samples){
     const age=now-Date.parse(sample.receivedUtc), cpu=sample.snapshot?.host?.cpuPercent;
     if(age>=0 && age<86400000 && Number.isFinite(cpu) && cpu>=0 && cpu<=100){
      const i=95-Math.floor(age/900000);
      peaks[i]=Math.max(peaks[i]??0,cpu);
     }
    }
    bars.value=peaks;
    state.value=peaks.some(x=>x!==null)?'ready':'empty';
   }catch{if(!signal.aborted)state.value='error';}
  }
  return {bars,state,load};
 },
 template:`<div class="cpu-series">
 <p>{{lang==='vi'?'CPU cao nhất mỗi 15 phút':'Peak CPU per 15 minutes'}}</p>
 <div v-if="state==='ready'">
 <div class="cpu-bars" role="img" :aria-label="'CPU max '+Math.max(...bars)+'%'">
 <i v-for="(v,i) in bars" :key="i" :title="v===null?'—':v+'%'" :style="{height:v===null?'0':Math.max(1,v)+'%'}"></i>
 </div><div class="cpu-axis"><span>−24h</span><span>−12h</span><span>0h</span></div></div>
 <p v-if="state==='error'" role="alert">{{lang==='vi'?'Không tải được lịch sử':'History unavailable'}}</p>
 <p v-if="state==='empty'">{{lang==='vi'?'Chưa có mẫu CPU':'No CPU samples'}}</p>
 <button type="button" :disabled="state==='loading'" @click="load">{{state==='loading'?'…':lang==='vi'?'Tải lịch sử 24 giờ':'Load 24-hour history'}}</button>
 </div>`
};
