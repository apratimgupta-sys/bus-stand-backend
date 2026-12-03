# Counter phone sync contract

This document is the contract between the counter phone app and the backend API. It covers
sign-in, push, pull, every result status and error code, the input limits and the clock rules.
The server enforces every rule here; the phone should apply the same checks before saving, so
that a record is refused at entry time rather than at sync time.

All JSON property names are camelCase. All timestamps are ISO-8601 with an offset (UTC
preferred). Ids are UUIDs (UUIDv7) generated on the phone. Money is always an integer number of
paise (`amountPaise`), never a decimal.

## 1. Sign-in and tokens

| Call | Body | Success |
| --- | --- | --- |
| `POST /api/auth/login` | `{ "username", "password", "deviceId" }` | 200 `{ "accessToken", "refreshToken", "role", "expiresAt" }` |
| `POST /api/auth/refresh` | `{ "refreshToken" }` | 200, same shape as login |
| `POST /api/auth/logout` (bearer token) | `{ "refreshToken" }` | 204 |

- The access token is a JWT valid for 30 minutes; send it as `Authorization: Bearer <token>`.
- The refresh token is valid for 30 days and is rotated on every refresh: store the new one.
- **Lost refresh response.** If the phone sends a refresh and never sees the answer, it may send
  the same (previous) refresh token again within 60 seconds of that refresh. The server then
  rotates the newest token instead and returns a fresh pair. After 60 seconds, or once the newer
  token has itself been used, the previous token is refused with 401.
- Tokens revoked by logout or by an admin password change are refused at once, with no grace.
- `deviceId` is required on login and push, at most 64 characters, and stable for the install.
- Failed logins are limited to 5 per minute per username and client address; the sixth gets
  429 `RATE_LIMITED`.
- Every endpoint except login, refresh and `/health` needs a valid access token. Without one the
  answer is 401 `UNAUTHORIZED`, even for a path that does not exist.

## 2. Push

`POST /api/sync/push` (Officer role). Send the outbox in chunks of at most 200 items; the server
accepts at most 500 items per push (officers + buses + entries together).

```json
{
  "deviceId": "0193a1c2-...",
  "officers": [
    { "id": "uuid", "name": "Rakesh Kumar", "createdAt": "2026-12-03T09:12:00Z" }
  ],
  "buses": [
    { "id": "uuid", "regNo": "JH01AB1234", "busType": 2, "createdAt": "2026-12-03T09:12:05Z" }
  ],
  "entries": [
    { "op": "create", "id": "uuid", "busId": "uuid", "officerId": "uuid",
      "tickets": 42, "amountPaise": 1260000, "deviceCreatedAt": "2026-12-03T09:13:00Z" },
    { "op": "update", "id": "uuid", "opId": "uuid", "officerId": "uuid",
      "busId": "uuid", "tickets": 40, "amountPaise": 1200000 },
    { "op": "void", "id": "uuid", "opId": "uuid", "officerId": "uuid",
      "voidReason": "Entered twice" }
  ]
}
```

The server applies officers first, then buses, then entries, each in request order and each on
its own: one bad item never sinks the others. The whole push is one database transaction, so
either every item's outcome below is stored, or (on 503) nothing is.

### Item fields

**Officer create:** `id` (required), `name` (required, at most 80 characters after trimming),
`createdAt`. Officers match by name ignoring case and extra spaces (see `nameKey` in
`shared/test-vectors.json`).

**Bus create:** `id` (required), `regNo` (required, at most 20 characters after trimming, must
contain at least one letter or digit), `busType` (`1` intrastate, `2` interstate), `createdAt`.
Buses match by registration ignoring case, spaces and punctuation (see `regKey` in the vectors).

**Entry create:** `id`, `busId`, `officerId`, `tickets`, `amountPaise`, `deviceCreatedAt`, all
required. `officerId` is the officer the entry belongs to. Bus and officer ids may be ids the
server merged into another record; they are resolved to the canonical record.

**Entry update:** `id`, `opId` (required), optional `officerId`, and any of `busId`, `tickets`,
`amountPaise`. Fields that are absent or null are not changed.

**Entry void:** `id`, `opId` (required), optional `officerId`, `voidReason` (required, not blank,
at most 500 characters).

- `opId` is the id of the phone's outbox row for this change. It must be a non-empty UUID, unique
  per change, and the same on every resend of that change. The server records each applied
  `opId`; a resend is answered `duplicate` and is never applied twice, so a resent sequence of
  edits can never replay an older value.
- `officerId` on update and void is the officer **on duty** who made the change, not the entry's
  officer. It is only written to the audit log and never changes the entry. If it is missing or
  unknown, the change is still applied and the audit row carries no officer name.
- The counter may update or void only entries whose business date is **today in IST by the
  server's clock**. Older entries are answered `rejected` / `DAY_LOCKED` (admin can still change
  them). The phone offers edit and void when the entry's business date is today in IST by the
  phone's clock; the server enforces `DAY_LOCKED` regardless. The phone records the server–phone
  clock offset at each pull and warns the officer when it exceeds 5 minutes.

### Response

200:

```json
{
  "results": [
    { "id": "uuid", "status": "accepted" },
    { "id": "uuid", "status": "merged", "canonicalId": "uuid" },
    { "id": "uuid", "status": "duplicate", "canonicalId": "uuid" },
    { "id": "uuid", "status": "rejected", "code": "DAY_LOCKED",
      "entry": { "id": "uuid", "busId": "uuid", "officerId": "uuid", "regNoSnapshot": "JH01AB1234",
                 "busTypeSnapshot": 2, "officerNameSnapshot": "Rakesh Kumar", "tickets": 42,
                 "amountPaise": 1260000, "businessDate": "2026-12-02",
                 "deviceCreatedAt": "2026-12-02T09:13:00Z", "isVoided": false, "voidReason": null,
                 "clockSuspect": false, "serverReceivedAt": "2026-12-02T09:13:05Z",
                 "updatedAt": "2026-12-02T09:13:05Z" } }
  ]
}
```

One result per item, in the order officers, buses, entries (request order within each).
`canonicalId`, `code` and `entry` are present only when they apply.

### Result statuses and what the phone does

| Status | Meaning | Phone action |
| --- | --- | --- |
| `accepted` | Stored. | Drop the outbox item; mark the record synced. |
| `duplicate` | Already stored (resend of a create, an already applied `opId`, an update whose values are already current, a void of a voided entry, or a bus/officer id the server had already merged). | Same as `accepted`. If `canonicalId` is present, apply it as for `merged`. |
| `merged` | A bus or officer with the same key already exists under another id; the phone's id is now an alias of it. If that record had been deactivated, it is active again. | Rewrite the local id to `canonicalId` everywhere, including pending outbox items, then drop the outbox item. |
| `rejected` | The server will never accept this item as sent. `code` says why. The item is stored server-side (with the payload as sent) for admin follow-up. | Drop the outbox item and mark the local record `needsAdmin`. If `entry` is present (rejected update or void), replace the local copy with that server entry and keep the `needsAdmin` mark. |

Apply `canonicalId` whenever it is present, whatever the status: a `merged` answer that was lost
in transit comes back as `duplicate` with `canonicalId` on the resend.

Item-level codes: `VALIDATION` (the item breaks a rule in section 5, references an unknown bus or
officer on create, reuses an `opId` of another entry, is missing `opId`, changes a voided entry,
has an unknown `op`, or holds data the database cannot store), `NOT_FOUND` (update or void of an
entry id the server does not have, for example because its create was rejected), `DAY_LOCKED`
(update or void of an entry from an earlier IST day).

### Push HTTP outcomes

| HTTP | Code | Meaning | Phone action |
| --- | --- | --- | --- |
| 200 | | Results as above. | Apply results. |
| 400 | `VALIDATION` | The push itself is malformed: `deviceId` missing or longer than 64, more than 500 items, a null item, malformed JSON, or a value of the wrong type or out of the JSON type's range (for example `tickets` above 2,147,483,647). The `errors` member names the field; its text is for diagnosis only. | A client bug. Keep the outbox, stop retrying this push automatically, and surface the error. |
| 401 | `UNAUTHORIZED` | Access token missing, invalid or expired. | Refresh the token, then resend the same push. If the refresh also gets 401, sign in again; keep the outbox. |
| 403 | `FORBIDDEN` | Signed in as Admin, not Officer. | Sign in with the counter account; keep the outbox. |
| 503 | `RETRY` | The push was rolled back (server busy, lost connection or a server fault). Nothing was stored. | Keep the outbox and resend the same items later with back-off (5 s doubling to 5 min). |
| 500 | `INTERNAL` | Unexpected server error. | As for 503. |

Neither 429 nor 503 carries a `Retry-After` header; use the back-off above.

## 3. Pull

`GET /api/sync/pull` (Officer role) returns:

```json
{
  "serverTime": "2026-12-03T10:00:00+00:00",
  "businessDate": "2026-12-03",
  "buses":    [{ "id": "uuid", "regNo": "JH01AB1234", "busType": 2, "isActive": true }],
  "officers": [{ "id": "uuid", "name": "Rakesh Kumar" }],
  "entries":  [ /* EntryDto, as in the rejected result above */ ]
}
```

- Every entry also carries `clockSuspect` (bool), `serverReceivedAt` and `updatedAt` (UTC instants).
  The admin screens use them; the phone may ignore them.
- `businessDate` is today in IST by the server's clock.
- `buses` holds every bus, active or not. `officers` holds active officers only.
- `entries` holds every entry, voided included, whose business date is today or yesterday (IST).
- Replace the cached server copy for those two dates; keep local records that are still in the
  outbox on top.

## 4. Error codes

Every error response is an RFC 7807 problem (`application/problem+json`) with a stable `code`
member. Item results inside a 200 push response use the same codes.

| Code | HTTP | Where | Meaning |
| --- | --- | --- | --- |
| `VALIDATION` | 400, 415; push item | anywhere | Input breaks a rule; wrong content type (415). |
| `DAY_LOCKED` | push item | push update/void | The entry belongs to an earlier IST day. |
| `CONFLICT` | 409 | admin rename | Another bus or officer already has that registration or name. |
| `NOT_FOUND` | 404; push item | admin, unknown paths, push update/void | No such record or path (with a valid token). |
| `UNAUTHORIZED` | 401 | any protected call, login, refresh | Missing, invalid or expired token; wrong username or password. |
| `FORBIDDEN` | 403 | role-specific calls | Signed in with the wrong role. |
| `RATE_LIMITED` | 429 | login | Too many failed logins; wait a minute. |
| `RETRY` | 503 | push | Push rolled back; resend the same items later. |
| `INTERNAL` | 500 | anywhere | Unexpected server error; retry later. |
| `METHOD_NOT_ALLOWED` | 405 | any path | Wrong HTTP method for the path (a client bug). |

`/health` answers 200 or 503 without a code; it is for monitoring, not for the phone.

## 5. Input limits

| Field | Rule |
| --- | --- |
| `deviceId` | Required, at most 64 characters. |
| officer `name` | Required; at most 80 characters after trimming; not blank. |
| bus `regNo` | Required; at most 20 characters after trimming; at least one letter or digit. |
| `busType` | `1` (intrastate) or `2` (interstate). |
| `tickets` | Integer, 0 to 10,000 inclusive. |
| `amountPaise` | Integer, 0 to 10,000,000,000 inclusive (Rs 10 crore). |
| `voidReason` | Required on void; not blank; at most 500 characters. |
| ids, `opId` | Non-empty UUIDs. |
| items per push | At most 500 (send chunks of 200). |

Text may not contain the NUL character (U+0000); such an item is rejected `VALIDATION`.

## 6. Clock rules

The server files each entry under a business date: the IST calendar date (UTC+05:30, no daylight
saving) of `deviceCreatedAt`, with these exceptions. The thresholds are in
`shared/test-vectors.json` under `resolveConfig`, and the cases under `resolve`; the phone should
run the same vectors.

| Device time compared with the server | Business date | `clock_suspect` |
| --- | --- | --- |
| Before the floor (`minDeviceTime`, default 2026-01-01 00:00 IST; the server's `Entries__MinDeviceTime`) | Server's IST date | true |
| More than 5 minutes ahead (exactly 5 is fine) | Server's IST date | true |
| More than 72 hours behind (exactly 72 is fine) | Device's IST date | true |
| Otherwise | Device's IST date | false |

- Old device times are never rejected: a phone may sync a genuine offline backlog days later.
  Such entries keep their date and are flagged for review.
- An entry made at 23:58 IST and pushed at 00:01 IST stays on the earlier day. Pull still returns
  it (as yesterday's), but the counter can no longer update or void it (`DAY_LOCKED`).
- `clock_suspect` is visible to admin; it does not change how the phone treats the entry.
- Send `deviceCreatedAt` from the phone's clock at the moment the entry is saved, and never
  change it on resend.
