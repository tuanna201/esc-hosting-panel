// Pure helpers for the admin-only server management pages. No network and no write actions.
export const SERVER_VIEWS=['serverOverview','serverServices','serverTasks','serverLogs','serverNotify'];
export function uptimeLabel(seconds,lang){
 if(!Number.isFinite(seconds)||seconds<0)return '—';
 const d=Math.floor(seconds/86400),h=Math.floor(seconds%86400/3600),m=Math.floor(seconds%3600/60);
 if(d>0)return lang==='vi'?`${d} ngày ${h} giờ`:`${d} d ${h} h`;
 if(h>0)return lang==='vi'?`${h} giờ ${m} phút`:`${h} h ${m} min`;
 return lang==='vi'?`${m} phút`:`${m} min`;
}
const STATES={running:['Đang chạy','Running'],stopped:['Đã dừng','Stopped'],startPending:['Đang khởi động','Starting'],stopPending:['Đang dừng','Stopping'],paused:['Tạm dừng','Paused'],
 notInstalled:['Chưa cài đặt','Not installed'],accessDenied:['Không đủ quyền đọc','Access denied'],unavailable:['Không đọc được','Unavailable'],unsupported:['Không hỗ trợ','Unsupported'],unknown:['Không rõ','Unknown']};
export function serviceStateLabel(state,lang){return (STATES[state]||STATES.unknown)[lang==='vi'?0:1];}
export function gibLabel(bytes){return Number.isFinite(bytes)&&bytes>=0?(bytes/1073741824).toLocaleString(undefined,{maximumFractionDigits:1})+' GiB':'—';}
export function diskRows(snapshot){
 const disks=snapshot?.host?.disks;if(!Array.isArray(disks))return [];
 return disks.filter(d=>Number.isFinite(d?.totalBytes)&&d.totalBytes>0&&Number.isFinite(d.availableBytes)&&d.availableBytes>=0&&d.availableBytes<=d.totalBytes)
  .map(d=>({name:d.name,total:d.totalBytes,free:d.availableBytes,usedPercent:Math.round(100*(1-d.availableBytes/d.totalBytes))}));
}
export function memoryPercent(snapshot){
 const m=snapshot?.host?.memory;
 return m&&m.totalBytes>0&&m.availableBytes>=0&&m.availableBytes<=m.totalBytes?Math.round(100*(1-m.availableBytes/m.totalBytes)):null;
}
// Merge the agent's service states with the server-side allow-list. Unknown names from a snapshot are dropped.
export function serviceRows(snapshot,catalog){
 const defs=new Map((catalog||[]).map(c=>[c.name,c]));
 const seen=new Map();
 for(const s of [...(snapshot?.services||[]),...(snapshot?.serviceCatalog||[])])if(s&&defs.has(s.name))seen.set(s.name,s.state);
 return [...defs.values()].filter(d=>seen.has(d.name)).map(d=>({name:d.name,display:d.display,state:seen.get(d.name),start:!!d.start,stop:!!d.stop,restart:!!d.restart}));
}
// Which control buttons to offer. Nothing is offered unless control is enabled on the server and the data is fresh.
export function availableActions(row,controlEnabled,fresh){
 if(!controlEnabled||!fresh||!row)return [];
 const running=row.state==='running',stopped=row.state==='stopped';
 const out=[];
 if(row.start&&stopped)out.push('start');
 if(row.restart&&running)out.push('restart');
 if(row.stop&&running)out.push('stop');
 return out;
}
export function confirmationValid(service,typed){return typeof service==='string'&&service.length>0&&typed===service;}
export function commandStateLabel(state,lang){
 const m={queued:['Đang chờ Agent','Waiting for Agent'],leased:['Đang thực hiện','Running'],succeeded:['Thành công','Succeeded'],failed:['Thất bại','Failed']};
 return (m[state]||[state,state])[lang==='vi'?0:1];
}
export function auditPrefixes(){return [['','all'],['server.','server'],['agent.','agent'],['login','login'],['github','github']];}
export function filterAudit(events,prefix,outcome){
 return (events||[]).filter(e=>(!prefix||String(e.actionName??e.action??'').startsWith(prefix))&&(!outcome||e.outcome===outcome));
}
