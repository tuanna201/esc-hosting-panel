# Customer notices (bulk e-mail)

Admin-only announcement mail to customers ("Thông báo hàng loạt cho khách"). Uses the existing SMTP settings (Cài đặt → Cài đặt email). **Default OFF.**

| Setting | Effect |
|---|---|
| `ESC_PANEL_BULK_NOTICE=1` (API/panel) | enables the three endpoints below and shows "Gửi thông báo" on the Customers page. Without it the button is hidden and the API answers `409 notice_disabled`. |

No migration, no new table.

## Rules

- Recipients: enabled customer **owner** accounts with a valid contact e-mail. Sub-users, resellers, administrators and suspended accounts never receive mail. One mail per address even if two customers share it.
- Audience: the customers selected in the list, or "all active customers with an e-mail". At most 200 recipients per send; more is refused (`too_many`): select in batches.
- Text: subject up to 120 characters, plain-text message up to 5000. Sent as plain text plus HTML-escaped paragraphs; no links, markup or attachments.
- Safeguards: admin session only, not from a login-as session, fresh authenticator code while MFA is on, and the person must type the exact recipient count they were shown (`count_changed` if the audience moved in the meantime). Rate limit: 5 requests a minute.
- Logging: one audit row per send (`notice.bulk.sent.<sent>of<total>`); neither addresses nor the message text are stored. Send is sequential with a 30 s limit per mail and 10 min overall; failures are counted, not retried.
- Sent mail cannot be recalled: the dialog says so.

## API

- `GET /api/v1/admin/notices/support` → `{enabled, mfaRequired, mailConfigured, max}`
- `POST /api/v1/admin/notices/preview` `{all | accountIds}` → `{recipients, withoutEmail, tooMany, max}`
- `POST /api/v1/admin/notices/send` `{all | accountIds, subject, body, expectedCount, totpCode}` → `{sent, failed}`

## Not covered

Scheduling, templates, per-reseller audiences, delivery tracking and unsubscribe handling. Customers without a contact e-mail are skipped (fill the contact profile first).
