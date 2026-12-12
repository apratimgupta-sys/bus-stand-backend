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

## 7. v2 additions (vehicles, vehicle passes, fees, shifts)

Everything in sections 1–6 still holds, byte for byte: a push that carries only `officers`,
`buses` and `entries` gets exactly the v1 results (same order, statuses, codes and JSON), and a
pull without `?v=2` gets exactly the v1 snapshot of §3 (no v2 member anywhere, no `shift` on
entries). The additions below are optional members; a v1 phone neither sends nor reads them. A v2
client opts in to the pull additions with `?v=2` (§7.2).

Responses are gzip- or brotli-compressed when the request sends `Accept-Encoding` (all JSON
answers except `/api/auth/*`). HTTP clients on the phone and in browsers decompress transparently.

### 7.1 Push: `vehicles` and `passes`

`POST /api/sync/push` accepts two more optional arrays. Absent or `null` means empty.

```json
{
  "deviceId": "0193a1c2-...",
  "officers": [], "buses": [], "entries": [],
  "vehicles": [
    { "id": "uuid", "regNo": "JH01CD5678", "vehicleTypeId": "uuid", "createdAt": "2026-12-03T09:12:05Z" }
  ],
  "passes": [
    { "op": "create", "id": "uuid", "vehicleId": "uuid", "officerId": "uuid",
      "vehicleTypeId": "uuid", "feePaise": 5000, "deviceCreatedAt": "2026-12-03T09:13:00Z" },
    { "op": "update", "id": "uuid", "opId": "uuid", "officerId": "uuid",
      "vehicleId": "uuid", "vehicleTypeId": "uuid", "feePaise": 4500 },
    { "op": "void", "id": "uuid", "opId": "uuid", "officerId": "uuid", "voidReason": "Wrong vehicle" }
  ]
}
```

**Order and cap.** The server applies, and answers, officers, buses, entries, **then vehicles,
then passes**, each in request order and each on its own (one savepoint per item, as in v1). The
order of the members in the JSON body does not matter. Because vehicles come before passes, a pass
whose `vehicleId` is a vehicle merged earlier in the same push is stored on the canonical vehicle.
The 500-item cap counts all five arrays together; more than 500, or a `null` item in any array, is
400 `VALIDATION` and nothing is stored. The whole push is still one transaction: on 503 `RETRY`
nothing from any array is stored.

**Vehicle ops.** Each `vehicles[]` item has an optional `op`: `create` (the default when `op` is
missing, so v2 devices that never send it are unchanged) or `setType`. Any other `op` is rejected
`VALIDATION`.

**Vehicle setType** (the counter relists a vehicle's type):
`{ "op": "setType", "id": "uuid", "vehicleTypeId": "uuid", "officerId": "uuid" }` (`officerId` is the
officer on duty, optional, for the audit only). `id` may be a merged alias id; it resolves to the
canonical vehicle. `vehicleTypeId` must be a known type, active or deactivated. There is no `opId` and
no applied-ops row: the op is idempotent by nature. Setting the type the vehicle already has is
`accepted` and changes and audits nothing; otherwise the type changes and one `Vehicle` /
`CounterUpdate` audit row records the old and new `vehicleTypeId` and the officer. The last write
wins against admin edits (both are audited). Stored passes are never changed. Results: `accepted`;
`rejected` `VALIDATION` for an unknown vehicle id, a missing or unknown `vehicleTypeId`, or an empty
`id`.

**Vehicle create:** `id` (required), `regNo` (required; at most 20 characters after trimming; at
least one letter or digit), `vehicleTypeId` (required; must be a known vehicle type, active or
deactivated), `createdAt`. Vehicles match by registration key (`regKey` in `shared/test-vectors.json`)
under **any spelling** of the number: the canonical (padded) spelling first, then the key as sent,
then each padding of the serial (`regSpellings` in `shared/test-vectors.json`; the web's
`core/regNo.ts` and the server's `Domain/RegSpellings.cs` both check it). So JH01AB123 and JH01AB0123
are one vehicle. New devices send new numbers in the canonical form (JH01AB0123); rows saved earlier
keep the spelling they were typed in, and the server stores a new row's key as sent (it does not
rewrite or pad). Buses still match by the exact key. The vehicle list is separate from the bus list.

| Result | When |
| --- | --- |
| `accepted` | New vehicle stored. |
| `duplicate` | The id is already stored; or the id was already merged (then with `canonicalId`). |
| `merged` + `canonicalId` | Another vehicle already has this registration under some spelling. The phone's id becomes an alias of it. The existing vehicle **keeps its own type** (the first to reach the server wins); if it had been deactivated it is active again. |
| `rejected` `VALIDATION` | Blank, over-long or symbol-only `regNo`; missing or unknown `vehicleTypeId`; empty `id`; data the database cannot store. |

**Pass create:** `id`, `officerId`, `vehicleTypeId`, `feePaise`, `deviceCreatedAt` are required.
`vehicleId` is optional: absent or `null` is a pass saved without a registration, stored with a null
vehicle and a null registration snapshot (an unknown `vehicleId` is still `VALIDATION`).
`vehicleId` and `officerId` may be merged ids; they resolve to the canonical record.
`vehicleTypeId` and `feePaise` are the type and fee the device charged: the server stores them as
they are (a type deactivated meanwhile is still accepted: the money was collected), with snapshots
of the canonical vehicle's registration and of the type's name. After a merge the pass therefore
keeps its own type and fee, even when the canonical vehicle has another type. Later fee changes or
type renames never change a stored pass.

- `feePaise`: integer, 1 to 10,000,000,000 inclusive.
- Business date, `clock_suspect` and **shift** follow section 6, from the same instant: the device
  time, or the server receive time when the device clock is before the floor or more than 5
  minutes ahead. (A device time more than 72 hours behind keeps its own date and shift, flagged
  `clock_suspect`.)
- **Shift:** `morning` when that instant's IST time of day is before 13:00, else `evening`
  (12:59:59 IST is morning, 13:00:00 is evening).
- **Fee differs:** the server sets `feeDiffers` when `feePaise` is not the fee list's fee for the
  pass's type on its business date (the latest fee row whose effective-from is on or before that
  date; ties go to the latest change), or when the type has no fee then. It is a flag for the
  admin; the pass is still accepted.

**Pass update:** `id`, `opId` (required), optional `officerId` (on duty, audit only), and any of
`vehicleId`, `vehicleTypeId`, `feePaise`; absent or `null` fields are not changed. A new
`vehicleId` (aliases resolved) updates the registration snapshot; without `vehicleTypeId` the pass
then takes that vehicle's type. `feeDiffers` is recomputed for the new type and fee. Business date,
shift and officer never change.

**Pass void:** `id`, `opId` (required), optional `officerId`, `voidReason` (required, not blank,
at most 500 characters).

Pass ops follow the entry rules of section 2 exactly:

- `opId` idempotency: an applied `opId` is recorded; a resend is `duplicate` and never applied
  twice. Op ids share one space with entry ops: an `opId` already used by an entry or by another
  pass is `rejected` `VALIDATION`.
- A resend of a create (same `id`), of an applied void, or of an update whose values are already
  current is `duplicate`, whatever the day.
- The counter may update or void only passes whose business date is today in IST by the server's
  clock; older ones are `rejected` `DAY_LOCKED`.
- `NOT_FOUND`: update or void of a pass id the server does not have.
- `VALIDATION`: a rule above broken; unknown vehicle, officer or type; missing `opId`; a change to
  a voided pass; an unknown `op`; data the database cannot store.
- Every rejected vehicle or pass is stored in the server's rejected items (kind `vehicle` or
  `pass`, with the item as sent), as in v1.

**Rejected pass update or void.** Like `entry` for entries, the result carries the server's current
pass as `pass` when that pass exists (it is absent for `NOT_FOUND`). Replace the local copy with it
and mark it `needsAdmin`:

```json
{ "id": "uuid", "status": "rejected", "code": "DAY_LOCKED",
  "pass": { "id": "uuid", "vehicleId": "uuid", "regNoSnapshot": "JH01CD5678",
            "vehicleTypeId": "uuid", "vehicleTypeNameSnapshot": "Car", "feePaise": 5000, "feeDiffers": false,
            "officerId": "uuid", "officerNameSnapshot": "Rakesh Kumar", "businessDate": "2026-12-02",
            "shift": "evening", "deviceCreatedAt": "2026-12-02T09:13:00+00:00", "isVoided": false,
            "voidReason": null, "updatedAt": "2026-12-02T09:13:05+00:00" } }
```

Statuses, phone actions and HTTP outcomes are otherwise those of section 2 (`merged` and
`canonicalId` apply to vehicles as they do to buses: rewrite the local vehicle id everywhere,
including pending passes in the outbox).

### 7.2 Pull: new members

`GET /api/sync/pull?v=2` returns the v1 members first, unchanged, then four more, and each entry
gains `shift`. The query parameter is the opt-in: without it, or with any value other than `2`,
the pull is the v1 snapshot of §3 and none of the members below are read or sent (so a v1 phone
does not download the vehicle list it would ignore).

```json
{
  "serverTime": "...", "businessDate": "2026-12-03", "buses": [], "officers": [],
  "entries": [ { "...v1 fields...": "", "shift": "evening" } ],
  "vehicleTypes": [ { "id": "uuid", "name": "Car", "sortOrder": 3, "isActive": true } ],
  "feeHistory": [ { "id": "uuid", "vehicleTypeId": "uuid", "feePaise": 5000, "effectiveFrom": "2000-01-01",
                    "changedByRole": "System", "officerName": null, "reason": "Initial fee",
                    "createdAt": "2026-12-08T00:00:00+00:00" } ],
  "vehicles": [ { "id": "uuid", "regNo": "JH01CD5678", "vehicleTypeId": "uuid", "isActive": true } ],
  "passes": [ { "id": "uuid", "vehicleId": "uuid", "regNoSnapshot": "JH01CD5678", "vehicleTypeId": "uuid",
                "vehicleTypeNameSnapshot": "Car", "feePaise": 5000, "feeDiffers": false, "officerId": "uuid",
                "officerNameSnapshot": "Rakesh Kumar", "businessDate": "2026-12-03", "shift": "evening",
                "deviceCreatedAt": "2026-12-03T09:13:00+00:00", "isVoided": false, "voidReason": null,
                "updatedAt": "2026-12-03T09:13:05+00:00" } ]
}
```

A pass saved without a registration has `"vehicleId": null` and `"regNoSnapshot": null`.

- `entries[].shift`: `morning` / `evening`, appended after the v1 fields (v2 pull only).
- `vehicleTypes`: every type, deactivated included, by display order (`sortOrder`, then name);
  the same shape as `GET /api/fees` `types`.
- `feeHistory`: every fee row of every type, future ones included, newest change first; the same
  shape as `GET /api/fees` `history`. The fee on a date is the latest row whose `effectiveFrom` is
  on or before it (ties: latest `createdAt`).
- `vehicles`: active vehicles only.
- `passes`: every pass, voided included, whose business date is today or yesterday (IST), newest
  device time first. Replace the cached server copy for those two dates; keep local passes that are
  still in the outbox on top.

Money is integer paise everywhere (`feePaise`); shift values are `morning` / `evening`.

### 7.3 Codes

No new codes. `VALIDATION`, `NOT_FOUND` and `DAY_LOCKED` apply to passes as to entries;
`VALIDATION` to vehicles as to buses. Rejected items now have kinds `vehicle` and `pass` besides
`officer`, `bus` and `entry`.

### 7.4 Admin additions (passes, vehicles, shifts, deposits, dashboard)

All routes are Admin-only and online-only (Officer: 403, no token: 401). Money is integer paise; shifts are
`morning` / `evening`; a pass is the `PassDto` of §7.2. Errors are problem responses with `code`:
`VALIDATION` 400, `NOT_FOUND` 404, `CONFLICT` 409.

**`GET /api/admin/passes?date=YYYY-MM-DD[&feeDiffers=true|false]`** — every pass of the business date
(voided included, newest first). `feeDiffers` filters the list only; `totals` always cover the whole day's
non-voided passes.

```json
{ "date": "2026-12-03",
  "passes": [ { "id": "…", "vehicleId": "…", "regNoSnapshot": "JH01AB1234", "vehicleTypeId": "…",
                "vehicleTypeNameSnapshot": "Car", "feePaise": 5000, "feeDiffers": false, "officerId": "…",
                "officerNameSnapshot": "…", "businessDate": "2026-12-03", "shift": "morning",
                "deviceCreatedAt": "…", "isVoided": false, "voidReason": null, "updatedAt": "…" } ],
  "totals": { "count": 3, "feePaise": 12000,
              "byType":  [ { "vehicleTypeId": "…", "vehicleTypeName": "Car", "count": 2, "feePaise": 10000 } ],
              "byShift": [ { "shift": "morning", "count": 1, "feePaise": 5000 },
                           { "shift": "evening", "count": 2, "feePaise": 7000 } ] } }
```

**`PUT /api/admin/passes/{id}`** — `{ "vehicleTypeId"?, "regNo"?, "feePaise"?, "reason", "updatedAt"? }` → the
updated `PassDto`. Works on any day. `reason` is required (≤ 500). Unset fields do not change. `updatedAt`, when
sent, must equal the pass's current `updatedAt` (microsecond precision) or the call is `409 CONFLICT` and nothing
changes; use the `updatedAt` of the last response for the next edit. `regNo` is looked up by registration key
under any spelling, as in vehicle create (spaces/case/punctuation and padding zeros ignored, ≤ 20 chars): an existing vehicle is used (an inactive one is reactivated, as in the sync merge), an unknown registration creates a
vehicle (of `vehicleTypeId`, else the pass's type; audited as `Vehicle`/`Create`). Moving a pass to another
vehicle without sending `vehicleTypeId` moves the type snapshot to that vehicle's type and keeps the fee (§7.1), so
`feeDiffers` is recomputed and often becomes `true`. A voided pass cannot be edited (`VALIDATION`). A request that
changes nothing returns 200 with no audit row. Audit action `AdminUpdate` (old/new values, reason).

**`POST /api/admin/passes/{id}/void`** — `{ "reason", "updatedAt"? }` → the voided `PassDto`; same `reason` and
`updatedAt` rules; voiding a voided pass returns 200 without a new audit row. Audit action `AdminVoid`.

**`GET /api/admin/passes/{id}/audit`** — the pass's audit rows, newest first, same row shape as `GET /api/admin/audit`
(`id, entity, entityId, action, oldValues, newValues, reason, actorRole, officerName, deviceId, at`); 404 for an
unknown pass.

**`GET /api/admin/vehicles[?q=text]`** — every vehicle, active and inactive, by registration (at most 200 rows):
`[ { "id", "regNo", "vehicleTypeId", "isActive" } ]`. `q` is normalised like a registration key (spaces, case and
punctuation ignored) and matched anywhere inside the vehicle's key; blank or punctuation-only `q` lists all.

**`PUT /api/admin/vehicles/{id}`** — `{ "vehicleTypeId"?, "regNo"? }` → `{ "id", "regNo", "vehicleTypeId", "isActive" }`.
Same rules as bus edits: a registration change re-keys the vehicle and must stay unique under any spelling of the
number (another vehicle holding JH01AB123 makes JH01AB0123 a `409 CONFLICT`; a vehicle may take another spelling of its own number),
over-long or blank → `VALIDATION`; an unknown `vehicleTypeId` → `VALIDATION`. Existing passes keep their
snapshots. Audit `Vehicle`/`MasterUpdate`.

**`GET /api/admin/shifts?date=YYYY-MM-DD`** — always both shifts, morning first:

```json
{ "date": "2026-12-03",
  "shifts": [ { "shift": "morning", "ticketsPaise": 12550, "passesPaise": 5000, "expectedPaise": 17550,
                "deposit": { "id": "…", "date": "2026-12-03", "shift": "morning", "amountPaise": 17000,
                             "expectedAtRecordingPaise": 17550, "note": "Bank slip 17",
                             "recordedAt": "…", "updatedAt": "…" },
                "differencePaise": -550, "changedSinceDepositPaise": 0 },
              { "shift": "evening", "ticketsPaise": 4000, "passesPaise": 7000, "expectedPaise": 11000,
                "deposit": null, "differencePaise": null, "changedSinceDepositPaise": null } ] }
```

`expectedPaise` = `passesPaise` (non-voided pass fees of the shift) when config `Features:TicketEntries` is off (the default; env `Features__TicketEntries`), or `ticketsPaise` (non-voided entries' amounts) + `passesPaise` when it is on; `ticketsPaise` is always the real ticket total. Computed live. `differencePaise` = deposit − current expected (negative = shortfall);
`changedSinceDepositPaise` = current expected − `expectedAtRecordingPaise`; both `null` without a deposit.

**`POST /api/admin/deposits`** — `{ "date", "shift", "amountPaise", "note"? }` → 201 with the deposit object above.
`amountPaise` 0 … 10 000 000 000, `note` ≤ 500. `date` may not be after today's IST business date (`VALIDATION`; deposits cannot be deleted). One per (date, shift): a second is `409 CONFLICT`. Stores
`expectedAtRecordingPaise` = the expected cash at that moment; audit `ShiftDeposit`/`Create`.

**`PUT /api/admin/deposits/{id}`** — `{ "amountPaise", "note"?, "reason" }` → 200 with the deposit. Replaces amount
and note (a missing `note` clears it); `reason` required (≤ 500). It also re-snapshots `expectedAtRecordingPaise` to
the current expected cash of that shift (read in the same snapshot as the update), so `changedSinceDepositPaise` is
0 right after a correction. Audit `ShiftDeposit`/`AdminUpdate` with old/new `amountPaise`, `note` and
`expectedAtRecordingPaise` and the reason (none when none of the three changed). Two corrections at once: the last
write wins, both audited.

**`GET /api/admin/dashboard?from=YYYY-MM-DD&to=YYYY-MM-DD[&vehicleTypeId=…][&shift=morning|evening][&officerId=…]`** —
totals for a range of business dates (both inclusive), computed live. Repeat `vehicleTypeId` / `officerId` for
several values (inactive types and officers allowed). `VALIDATION` 400 when a date is missing or not YYYY-MM-DD,
`from` > `to`, `to` is after today (IST), `from` is before 2020-01-01, the span is over 366 days, an id is not a
UUID or unknown, or `shift` is not `morning` / `evening`.

```json
{ "from": "2026-12-05", "to": "2026-12-11", "bucket": "day",
  "previous": { "from": "2026-11-28", "to": "2026-12-04" },
  "ticketsIncluded": false,
  "kpis": { "collectionPaise": 2450000, "passes": 412, "depositedPaise": 2100000, "expectedPaise": 2450000,
            "differencePaise": -5000, "shiftsNotDeposited": 2, "voids": 3, "feeDiffers": 5, "ticketsPaise": 0 },
  "previousKpis": { …same shape as kpis… },
  "series":   [ { "start": "2026-12-05", "collectionPaise": 350000, "passes": 61 } ],
  "byType":   [ { "vehicleTypeId": "…", "name": "Car", "passes": 210, "collectionPaise": 1050000 } ],
  "byHour":   [ { "hour": 0, "passes": 0, "collectionPaise": 0 } ],
  "byOfficer":[ { "officerId": "…", "name": "Rakesh Kumar", "passes": 230, "collectionPaise": 1300000 } ],
  "deposits": [ { "date": "2026-12-11", "shift": "evening", "expectedPaise": 180000, "depositedPaise": null, "differencePaise": null } ],
  "issues":   [ { "passId": "…", "date": "2026-12-11", "time": "14:20", "regNo": "JH01AB1234", "type": "Car",
                  "kind": "feeDiffers", "feePaise": 6000, "officer": "Rakesh Kumar" } ] }
```

- Voided passes are left out of every total; `kpis.voids` counts them and `kpis.feeDiffers` counts non-voided passes
  with `feeDiffers`.
- **Filters:** `collectionPaise`, `passes`, `voids`, `feeDiffers`, `series`, `byType`, `byHour`, `byOfficer` and `issues`
  follow every filter. `depositedPaise`, `expectedPaise`, `differencePaise`, `shiftsNotDeposited`, `ticketsPaise` and
  `deposits` follow only `shift` (a deposit belongs to a shift, not to a type or an officer).
- **Deposit figures** are the `GET /api/admin/shifts` rows of every (date, shift) in the range: `expectedPaise` follows
  `Features:TicketEntries` exactly as there (`ticketsIncluded` echoes the switch; `ticketsPaise` is the real
  ticket total, as in that response). `depositedPaise` / `differencePaise` sum the shifts with a deposit;
  `shiftsNotDeposited` counts shifts with no deposit and an expected amount above 0.
- **`previous`** is the period of the same length ending the day before `from`, clamped to start no earlier than
  2020-01-01; it is `null` (and `previousKpis` all zeros) when `from` is 2020-01-01. `previousKpis` uses the same filters.
- **`bucket`:** `day` up to 31 days, `week` up to 182 days (weeks start on Monday; the first bucket may start before
  `from`), else `month` (starts on the 1st). `series` has one entry per bucket, oldest first, empty buckets as zeros.
- **`byHour`:** always 24 entries (hour 0–23, IST) of the instant the business date comes from: the device time, or
  the server receive time when the device clock was reset or ahead (clock_suspect, §6).
- **`byType` / `byOfficer`:** grouped by id, named by the snapshot on the latest received pass, sorted by
  `collectionPaise`, highest first.
- **`deposits`:** one row per (date, shift) in the range, newest first (evening before morning); `depositedPaise`
  and `differencePaise` (deposit − current expected) are `null` without a deposit.
- **`issues`:** the latest 20 voided or fee-differs passes (by that instant), `kind` `void` (wins when both) or
  `feeDiffers`; `time` is HH:mm IST.

**`GET /api/admin/passes/export?from=YYYY-MM-DD&to=YYYY-MM-DD[&vehicleTypeId=…][&shift=morning|evening][&officerId=…]`** —
the passes of the dashboard filter as CSV. Same query string, range rules and `VALIDATION` 400s as the dashboard
(≤ 366 days, not after today IST, not before 2020-01-01, known ids). Admin only.

- **Response:** `text/csv; charset=utf-8`, UTF-8 with a BOM (so Excel reads ₹ and Hindi names), and
  `Content-Disposition: attachment; filename="passes_<from>_<to>.csv"`. Records end with CRLF.
- **Columns, in order:** `Date`, `Time (IST)`, `Shift`, `Registration`, `Vehicle type`, `Fee (₹)`, `Fee differs`,
  `Status`, `Void reason`, `Officer`, `Pass ID`.
- **Values:** `Date` is the business date (YYYY-MM-DD); `Time (IST)` is HH:mm of the instant the business date comes from
  (device time, or the server receive time when the device clock was reset or ahead; §6, same as the dashboard's
  `byHour`); `Shift` is `Morning` / `Evening`; `Fee (₹)` is rupees with two decimals and a dot (`1234.50`);
  `Fee differs` is `Yes` / `No`; `Status` is `Active` / `Voided` (`Void reason` is empty unless voided); the registration,
  vehicle type and officer are the snapshots on the pass.
- **Rows:** every pass in the range, voided included, ordered by date, then time, then id. No row limit; the body is
  streamed from a database reader, never built in memory.
- **Escaping:** RFC 4180 (a field with a comma, quote, CR or LF is quoted, quotes doubled). A text field starting with
  `=`, `+`, `-`, `@`, tab or CR gets a leading `'` so a spreadsheet does not run it as a formula.
