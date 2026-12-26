// Pure rules for the Customers list toolbar. No network or DOM access here.
// Account status uses the existing admin API: PUT /api/v1/admin/accounts/{accountId}/enabled.
export const customerStatuses=['active','suspended'];

export function customerStatusOf(row) { return row&&row.enabled?'active':'suspended'; }

// Split the selected rows into the ones that change and the ones already in the target state.
export function planCustomerStatus(rows,next) {
  if(!customerStatuses.includes(next)) throw new Error('Unknown customer status');
  const changing=[], unchanged=[];
  for(const r of rows) (customerStatusOf(r)===next?unchanged:changing).push(r);
  return {next,changing,unchanged};
}

// Apply the plan one account at a time and report every outcome; one failure never hides the others.
export async function applyCustomerStatus(plan,send) {
  const enabled=plan.next==='active';
  const results=[];
  for(const r of plan.unchanged) results.push({accountId:r.accountId,ok:true,skipped:true});
  for(const r of plan.changing) {
    try { await send(r.accountId,enabled); results.push({accountId:r.accountId,ok:true,skipped:false}); }
    catch(e) { results.push({accountId:r.accountId,ok:false,skipped:false,error:String(e&&e.message||e)}); }
  }
  return results;
}

// Removing one customer: POST /api/v1/admin/customers/{id}/removal (docs/customer-removal.md). The server flag ESC_PANEL_CUSTOMER_REMOVAL decides,
// the dialog reads it from the preview and stays a read-only preview while it is off.
export const customerRemoveSupported=true;
// Move and convert are single admin-only transactions on the server (see MariaDbTenantAdminStore):
// POST /api/v1/admin/customers/move and /api/v1/admin/customers/convert-to-reseller. Either every
// selected customer changes or none do. Only the "custom" plan exists.
export const customerMoveSupported=true;
export const customerConvertSupported=true;
// Impersonation needs a dedicated, audited, time-boxed design.
export const customerImpersonateSupported=false;

export function customerProvider(row,adminLabel) { return row&&row.resellerNames?row.resellerNames:adminLabel; }

export function moveRequest(rows,owner) {
  return {url:'/api/v1/admin/customers/move',body:{accountIds:rows.map(r=>r.accountId),ownerId:owner,plan:'custom'}};
}
export function convertRequest(rows) {
  return {url:'/api/v1/admin/customers/convert-to-reseller',body:{accountIds:rows.map(r=>r.accountId),plan:'custom'}};
}
// Human message for a failed ownership change; 409 means the server refused to break tenant isolation.
export function ownershipError(status,vi) {
  if(status===409) return vi?'Không thể thực hiện: khách hàng không có tenant, dùng chung tenant với khách hàng khác chưa được chọn, hoặc chủ sở hữu không hợp lệ. Không có thay đổi nào được lưu.':'Cannot proceed: a customer has no tenant, shares a tenant with an unselected customer, or the owner is invalid. Nothing was changed.';
  if(status===403) return vi?'Bạn không có quyền.':'Not allowed.';
  if(status===404) return vi?'Không tìm thấy khách hàng hoặc chủ sở hữu.':'Customer or owner not found.';
  return vi?'Không thực hiện được yêu cầu.':'The request failed.';
}
