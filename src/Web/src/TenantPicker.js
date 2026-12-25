// The tenant is an internal scope. Show a chooser only when the account can really pick between several.
export function tenantChoices(principal, adminTenants=[]) {
  if(!principal) return [];
  if(principal.role==='Admin') return (adminTenants||[]).map(t=>({id:t.tenantId,label:t.displayName?t.displayName+' · '+t.tenantId:t.tenantId}));
  return (principal.tenants||[]).map(id=>({id,label:id}));
}
export function tenantPickerVisible(principal, adminTenants=[]) {
  return tenantChoices(principal,adminTenants).length>1;
}
// Returns the tenant to use automatically, or '' when the user must choose (or the current one is valid).
export function autoTenant(principal, current, adminTenants=[]) {
  const choices=tenantChoices(principal,adminTenants);
  if(choices.length===1&&current!==choices[0].id) return choices[0].id;
  return '';
}
export default {
  props:{modelValue:String,principal:Object,adminTenants:Array,lang:String},
  emits:['update:modelValue'],
  setup(props) {
    return {choices:()=>tenantChoices(props.principal,props.adminTenants), visible:()=>tenantPickerVisible(props.principal,props.adminTenants)};
  },
  template:`<label v-if="visible()">{{lang==='vi'?'Khách hàng':'Customer'}}<select :value="modelValue" @change="$emit('update:modelValue',$event.target.value)"><option value="">—</option><option v-for="c in choices()" :key="c.id" :value="c.id">{{c.label}}</option></select></label>`
};
