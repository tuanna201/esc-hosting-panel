# Customer sub-users

An owning customer can add extra logins for the same customer (an accountant, a developer). Sub-users are ordinary Customer accounts in the owner's tenant, with `parent_account_id` and `access_level` set (migration `064_customer_sub_users.sql`).

* Levels: `readonly` (can look, cannot change anything; any non-GET under `/api/` is refused except sign-in/out under `/api/v1/auth/`) and `manager` (everything the customer can do except managing sub-users). Anything unknown fails closed. Rules live in `SubUserPolicy` (Core) and are enforced by a gate on every API call (level cached for 10 s; changes also drop the cache entry on this server).
* Management (`/api/v1/tenants/{t}/sub-users`, list/create/update/delete): only the owner (a Customer with no parent, member of the tenant, live session). Sub-users cannot even read the list. Maximum 10 enabled sub-users per owner; passwords at least 12 characters, hashed like every account.
* Disabling, resetting a password or removing ends the sub-user's sessions. Removal keeps the row (audit history) but disables it and drops tenant access. Audit actions: `subuser.create`, `subuser.update`, `subuser.remove`.
* UI: "Người dùng phụ" section on the account page for Customer accounts.
* Not done: per-feature permissions beyond the two levels, email invitations (accounts are created with a password the owner hands over), MFA enrolment prompts for sub-users (existing MFA policy applies as for any customer).
