# Hosting plan expiry reminders

Subscriptions with an end date (`hosting_subscriptions.ends_utc`) get in-panel reminders. No email is sent and nothing is suspended or deleted by this feature.

* Thresholds: 30, 14, 7 and 1 day(s) left, and "ended" (0), one notice per threshold per end date (unique key `ux_plan_notice_once`). A plan found at 5 days left gets only the 7-day notice. Plans that ended more than 30 days ago stay quiet.
* Worker: hourly, database-only, on by default; `ESC_PANEL_PLAN_EXPIRY_NOTICES=0` turns it off. Migration `063_plan_expiry_notices.sql`.
* Admin: Alert Center section "Gói hosting sắp hết hạn" (`GET /api/v1/admin/plan-expiry-notices`, `POST .../{id}/acknowledge`, audit `plan.notice.acknowledge`). Changing the end date (renewal) or cancelling hides the old notice automatically.
* Customer: a warning line on the Websites page for each active plan ending within 30 days or already ended (no extra API; uses the subscription list the page already loads).
