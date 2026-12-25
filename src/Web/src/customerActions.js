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

// Removing a customer deletes IIS sites, databases, files and backups. There is no safe API for that
// (it needs a backup first and an audit trail), so the confirmation dialog stays a preview.
export const customerRemoveSupported=false;
// Moving a customer to a reseller changes tenant membership, which revokes the affected accounts'
// sessions and is not atomic across the old and new reseller. Converting a customer to a reseller
// clears its tenant assignments. Neither is exposed from this list yet.
export const customerMoveSupported=false;
export const customerConvertSupported=false;
// Impersonation needs a dedicated, audited, time-boxed design.
export const customerImpersonateSupported=false;

export function customerProvider(row,adminLabel) { return row&&row.resellerNames?row.resellerNames:adminLabel; }
