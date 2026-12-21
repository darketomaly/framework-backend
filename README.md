# Discord bot, website integrations and Notes API

## Guild-specific bot profile on startup

On startup, the bot now applies a guild-specific profile for guild `1577348049251078144`:

- nickname: `Arkms`
- avatar: `src/Sprites/bot-server-profile-placeholder.png`

This update is scoped to that guild only (it does not change the global bot username/avatar or other guild profiles).

## Contact form email

`POST /contact` accepts the website contact form and sends email through SMTP2GO. Configure `SMTP2GO_API_KEY`, `CONTACT_EMAIL_FROM`, and `CONTACT_EMAIL_TO` in the backend environment. To change the destination, update `CONTACT_EMAIL_TO` and restart/redeploy the backend; no SMTP2GO configuration change is needed.

The endpoint explicitly uses the existing `Website` CORS policy so the frontend can read both success and error responses across origins. The policy also handles contact form preflight requests.

Email presentation is separate from delivery:

- `src/Integrations/ContactEmail.cs` owns form validation, runtime configuration, and SMTP2GO delivery.
- `src/Integrations/ContactEmailTemplate.cs` renders HTML-encoded contact details into embedded templates.
- `src/Integrations/EmailTemplates/ContactEmail.html` owns the email layout, colors, inline styles, and Rajdhani font loading. The outer background stays transparent to show the email client's own background; only the bordered card has a dark fill.
- `src/Integrations/EmailTemplates/ContactEmailLogo.html` owns the optional logo, enabled with `CONTACT_EMAIL_LOGO_URL`.

Templates are embedded in the backend assembly, so they are available after publishing without relying on the working directory. Rebuild/redeploy after editing them. Styles stay inline in the HTML templates for email-client compatibility. Rajdhani loads from Google Fonts in supported clients; clients that block web fonts (including Gmail and many Outlook versions) fall back to Arial/sans-serif.

## Notes cloud sync API

The backend now exposes account-scoped notes document persistence for `notes.darketomaly.com`.

### Sharing contracts and access enforcement

- Includes typed sharing contract definitions at `src/Notes/NotesSharingContracts.cs`.
- Includes the authorization resolver at `src/Notes/NotesAuthorizationResolver.cs`.
- Contracts define wire shapes for:
  - hierarchical share scopes (`scopeRootBoardId` with descendant inheritance),
  - effective access payloads (`canRead`/`canEdit`, effective role, owner flag),
  - invitation payloads and lifecycle statuses (`pending`, `accepted`, `revoked`, `expired`),
  - share-grant payloads (create/list/revoke) using GitHub-login invite targets,
  - board-link resolver payloads (`workspaceId`, `ownerUserId`, `boardId`, `boardTitle`) for board-only public share links,
  - optimistic-concurrency conflict envelopes (`error: "version_conflict"` + `current` snapshot).
- Contract normalization includes GitHub-login validation (`inviteeLogin`) aligned with frontend invite parsing rules.
- Persisted sharing metadata includes:
  - invitation login target support (`invitee_login`),
  - grant principal profile snapshots (`principal_login`, `principal_avatar_url`),
  - grant actor audit fields (`granted_by_user_id`, `revoked_by_user_id`),
  - pending-invite and active-scope listing indexes for collaborator operations,
  - board-link index foundation (`notes_board_index`) maintained by a `notes_documents` trigger for board-id resolution.
- Resolver behavior:
  - owner has full access,
  - grants on a scope board inherit to descendants,
  - overlapping grants choose strongest role (`editor` over `viewer`),
  - revoked/non-accepted grants are ignored.
- Runtime notes endpoints now support scoped collaboration read/write enforcement when `ownerUserId`/scope parameters are used, while preserving existing owner full-document flows.
- Realtime protocol foundation now includes authenticated session negotiation at `GET /v1/notes/realtime/session` with owner/scope authorization and typed capability metadata (transport wiring still pending).

### Endpoints

- `GET /v1/auth/session`
  - Requires no request body.
  - Returns `{ authenticated: false }` when no/invalid/expired cookie exists.
  - Returns `{ authenticated: true, user }` when the shared session cookie is valid.
- `GET /v1/notes/document?workspaceId=default`
  - Requires authenticated session cookie.
  - Returns either the current document snapshot or an empty payload when no cloud document exists yet.
  - Optional scoped-collaboration query parameters:
    - `ownerUserId` (optional): target owner account to read from; defaults to authenticated user.
    - `boardId` (optional): requested board scope root id.
  - Scoped reads enforce authorization and return only the requested subtree (plus scope/access metadata).
  - Scoped read/save/conflict envelopes also include `scope.readableAncestors: [{ boardId, boardTitle }]`, ordered from the highest readable ancestor to the requested board's parent. Only ancestors covered by the actor's current effective grants appear; a child-only grant returns an empty list. This is navigation metadata, not ancestor bodies or additional edit permission. Deploy this backend before the Notes breadcrumb update; older clients ignore the additive field. No document schema or database migration is needed.
- `PUT /v1/notes/document`
  - Requires authenticated session cookie.
  - JSON body:
    - `workspaceId` (optional, defaults to `default`)
    - `ownerUserId` (optional): target owner account to write into for shared collaboration scope
    - `scopeRootBoardId` (optional): required for scoped collaboration writes; identifies writable subtree root
    - `saveId` (optional, non-empty UUID): stable identity for one immutable save attempt; reuse it with identical payload/base/scope when retrying
    - `baseVersion` (required, non-negative integer)
    - `document` (required JSON object)
  - Success returns the committed `version`, document and `saveId` when supplied.
  - Uses optimistic concurrency. An identical actor/payload-bound retry is acknowledged without another write only while the latest version is `baseVersion + 1`. The submitted document and normalized owner/workspace/scope/base are SHA-256 fingerprinted; one latest identity is stored atomically with each document mutation, not an unbounded receipt log.
  - Otherwise a stale `baseVersion` returns `409` with:
    - `error: "version_conflict"`
    - `current: { workspaceId, version, updatedAt, document }`
  - Scoped writes enforce authorization and reject out-of-scope writes with `403`.
  - Authorization is checked before replay detection. Changed payloads/different actors cannot reuse an identity, and revoked access cannot replay a previously accepted scoped write. If another write has advanced the document, even an earlier committed attempt returns 409 rather than overwriting it. Clients must retain unresolved edits and reconcile explicitly, not choose a winner from client timestamps.
  - Legacy clients omitting `saveId` retain ordinary optimistic-concurrency behavior; they cannot use identity-based lost-response recovery.
- `GET /v1/notes/realtime/session?workspaceId=default`
  - Requires authenticated session cookie.
  - Returns a typed realtime session envelope (`realtime.protocolVersion`, session metadata, and capability flags) for future cursor/caret presence transport.
  - Optional scope query parameters:
    - `ownerUserId` (optional): target owner account for shared collaboration sessions.
    - `boardId` (optional for owner, required for shared sessions): scope root board id used for access enforcement.
  - Enforces hierarchical read access using the same scoped authorization resolver as document endpoints.
- `GET /v1/notes/boards?query=<title>&limit=<1-100>&cursor=<opaque>`
  - Requires a verified authenticated session cookie; discovers the user's own and direct/inherited shared boards across owner/workspace scopes without a known board ID.
  - Returns the `notes-accessible-boards.v1` metadata envelope described below. Does not load note bodies or call GitHub.
- `GET /v1/notes/share/user-suggestions?q=<query>&limit=<1-10>`
  - Requires authenticated session cookie.
  - Proxies GitHub public user search for invite autocomplete suggestions.
  - `q` supports GitHub login-style characters (letters, numbers, hyphens), and optional leading `@` is accepted.
  - Returns normalized query and a suggestion list (`userId`, `login`, `avatarUrl`, `profileUrl`).
- `POST /v1/notes/share/grants`
  - Requires authenticated session cookie.
  - Directly grants access to a GitHub login (no pending acceptance step).
  - Request shape: `{ workspaceId, scopeRootBoardId, role, inviteeLogin }`.
  - Response shape: `{ grant, notification: { status, reason? } }` where `grant` includes scope/role/principal profile fields and timestamps. Notification status is independent of access; see below.
- `GET /v1/notes/share/grants?workspaceId=<id>&boardId=<id>&ownerUserId=<id?>`
  - Requires authenticated session cookie.
  - By default, lists active **direct** grants for a readable board scope; the existing response is unchanged.
  - `ownerUserId` is optional; when provided, the caller must have read access to that owner/scope (used by shared-link collaborators).
  - Response shape: `{ workspaceId, ownerUserId, boardId, grants[] }`.
  - Opt in to effective direct/inherited collaborators with `&view=effective-v1`; see the contract below. Unknown/empty `view` values return `400 invalid_collaborator_view`.
- `GET /v1/notes/share/resolve-board-link?boardId=<id>`
  - No authenticated session required.
  - Resolves canonical board-link context from backend index.
  - Response shape: `{ workspaceId, ownerUserId, boardId, boardTitle }`.
  - Returns:
    - `404` (`board_not_found`) when board id does not exist,
    - `409` (`board_id_not_unique`) when multiple owner/workspace documents match the same board id.
- `DELETE /v1/notes/share/grants/{grantId}?workspaceId=<id>`
  - Requires authenticated session cookie.
  - Revokes an active grant by id (owner-managed only).
  - Response shape: `{ grant }` (revoked grant snapshot).

### Collaborator notification email

After a **new direct grant commits**, the backend attempts one SMTP2GO notification. Access is active immediately; there is no acceptance step. Repeating an active grant or changing its role does not resend. Revoke/re-add creates a new grant and may notify again. Insert detection uses the existing grant sequence/unique constraint atomically, including concurrent requests, without another migration.

Configure these on **framework-backend only** and restart/redeploy:

| Setting | Purpose |
|---|---|
| `SMTP2GO_API_KEY` | Existing SMTP2GO API key, shared with the contact integration. |
| `CONTACT_EMAIL_FROM` | Existing contact-form sender address, reused for collaborator notifications with the Notes-only display name **Darketomaly Notes**. |
| `NOTES_SHARE_EMAIL_BOARD_URL` | Optional HTTPS page URL, default `https://darketomaly.com/tools/notes`. Must have no credentials, query or fragment. |
| `GITHUB_API_TOKEN` | Existing GitHub token; needed only for the public-email fallback, not stored verified contacts. |

The contact form and collaborator notifications both run in this backend, so the existing sender and API key need no cross-repository handoff, new mail variables or separate SMTP2GO user. Notes takes the address from either a bare or display-name-formatted `CONTACT_EMAIL_FROM` and applies `NotesShareEmailOptions.SenderDisplayName` (**Darketomaly Notes**) per message. The contact form retains its configured sender name/address unchanged. `CONTACT_EMAIL_TO` remains the contact form's destination; collaborator emails go to the resolved collaborator address instead.

Recipient resolution first reads the signed, verified sign-in contact from `auth_user_contacts` by stable GitHub user ID. If absent or undeliverable, an authenticated `GET https://api.github.com/user/{numeric-id}` reads only that user's public profile email; the returned ID and user type must match. Private email is not obtainable this way. Null addresses and GitHub `noreply.github.com` / `users.noreply.github.com` addresses are not used. Lookup/storage failures are explicit, not treated as a successful missing-email lookup, and public fallback addresses are not persisted.

Email contains the inviter's GitHub login, stored board title, granted role and **Open board** link; no note bodies or acceptance action. HTML is escaped. Links append only encoded `board` and `title`, never owner/workspace hints. Addresses, provider bodies and API keys are absent from sharing responses and notification logs. Autocomplete and collaborator rosters gain no address fields.

`POST /v1/notes/share/grants` still returns HTTP 200 with the saved grant when email cannot be sent:

| `notification.status` | Optional `reason` / meaning |
|---|---|
| `accepted` | SMTP2GO acknowledged one recipient with no failures; **not proof of inbox delivery**. |
| `unavailable` | `no_email`, `github_not_configured` or `recipient_lookup_failed`. |
| `failed` | `not_configured` or explicit `provider_rejected`. |
| `unknown` | `delivery_unconfirmed`: timeout, network failure or invalid/ambiguous acknowledgement. |
| `not_requested` | `already_shared` or `request_cancelled` before sending. |

Recipient lookup has a five-second deadline across storage/HTTP/body; sending has a ten-second header/body deadline. Both honor request cancellation and disable HTTP redirects. Neither lookup nor send automatically retries. There is no durable queue, resend endpoint, delivery webhook, new notification table or exactly-once guarantee: process failure/cancellation after grant commit can lose email, and an ambiguous send is not replayed. A repeated add does not retry the email. Delivery failures never roll back access.

Deploy this backend before the corresponding Notes feedback update. Current Notes ignores the additive notification metadata; truthful per-recipient UI and a request budget covering these extra deadlines belong to the next frontend step. Prompt 1's contact migration/site integration is the prerequisite; this step needs no new SQL, main-site changes, session-version bump or Notes environment variable. No real email or deployment is performed by tests.

Focused checks use the safe database-free setup below with `FullyQualifiedName~NotesShareEmail|FullyQualifiedName~NotesSharingContractsTests|FullyQualifiedName~NotesShareGrantsApiTests|FullyQualifiedName~ContactEmail`. The optional `PostgresShareEmail_ConcurrentAddsNotifyOnlyOnceAndOnlyAfterCommit` case uses a **new disposable loopback** database and the existing sharing migrations: eight racing adds yield one notification after a separate connection can see the grant, role updates do not resend, and revoke/re-add can notify. All HTTP delivery/lookup tests are mocked.

### Accessible board discovery (Boards 1)

`NotesBoardsApi.cs` owns authenticated discovery; `NotesBoardListingContracts.cs` owns the versioned metadata and pagination contract; `NotesBoardListingRepository.cs` owns its metadata-only PostgreSQL statement. It reads the existing board index, the current actor's active grants and their invitation status, and conditionally records only that actor's signed GitHub profile in `notes_board_owner_profiles`. It never selects document JSON, scans note bodies, creates documents or writes index/grant rows.

```json
{
  "contractVersion": "notes-accessible-boards.v1",
  "boards": [
    { "ownerUserId": 7, "ownerLogin": "my-login", "workspaceId": "default", "boardId": "home", "boardTitle": "Home", "effectiveRole": "owner", "ancestors": [] },
    { "ownerUserId": 42, "ownerLogin": "company-owner", "workspaceId": "work", "boardId": "company", "boardTitle": "Company", "effectiveRole": "viewer", "ancestors": [] },
    { "ownerUserId": 42, "ownerLogin": "company-owner", "workspaceId": "work", "boardId": "team", "boardTitle": "Team", "effectiveRole": "editor",
      "ancestors": [{ "boardId": "company", "boardTitle": "Company", "effectiveRole": "viewer" }] }
  ],
  "nextCursor": null
}
```

The authenticated session alone selects the actor; `userId`, `ownerUserId` or `workspaceId` query hints cannot select another user's directory. Owners receive all indexed boards in their documents. Other actors receive only currently readable grant roots and descendants, with `editor` stronger than `viewer`. Overlapping grants deduplicate by `(ownerUserId, workspaceId, boardId)`, not board ID alone. Revoked grants, grants linked to non-accepted invitations and missing grant-root boards do not authorize discovery. Private siblings/ancestors and their names/IDs are never returned.

Each result includes additive `ancestors` metadata ordered from its highest readable ancestor to its parent, scoped to the result's owner/workspace. Every ancestor must independently occur in the same statement's actor-authorized board set; its effective role is its own, not the child's. A child-only grant has an empty array. Ancestors remain available when outside the current title search or result page, without loading document bodies. The Notes picker uses them as deduplicated navigation context for an indented, ancestor-first hierarchy with alphabetically sorted siblings; this does not change server paging order or authorize navigation. Existing v1 clients ignore the additive field, and Notes still accepts legacy rows without it (with hierarchy available only from live document metadata). Deploy this backend before Notes for complete directory hierarchy.

`query` is an optional trimmed, case-insensitive **literal title substring**, limited to 120 characters without control characters; `%` and `_` are not wildcard operators. `limit` defaults to 50 and accepts 1-100. Pages put own boards first, then order by owner ID and ordinal workspace/board ID, so renames do not invalidate the sort position. The query fetches only `limit + 1` rows and returns at most `limit`; a non-null `nextCursor` indicates another page. No total-count scan or silently truncated all-board list is used.

Cursors are opaque, bounded base64url continuation tokens tied to the authenticated actor and normalized query; changing the search/account requires restarting without a cursor. Page size may change. A cursor is **not authorization**: every page rechecks current grants and ancestry, including after revocation, moves or deletion. Paging is not a frozen directory snapshot; refresh from the first page to include new identities inserted before the current position. Clients should retain the full owner/workspace/board identity internally and recheck authorization through document loading before navigation.

Responses use `Cache-Control: no-store`. Empty discovery is `200` with `boards: []` and `nextCursor: null`, not an invented Home or a document initialization. Invalid/repeated query parameters or malformed/cross-account/search-mismatched cursors return `400` with `invalid_query`, `invalid_limit` or `invalid_cursor`; missing/invalid/expired sessions return `401 unauthorized`. Authentication configuration and missing/unavailable storage fail explicitly with `503`, never a successful empty list or full-document fallback.

The existing sharing and board-index migrations/indexes remain prerequisites. The additive owner-name update additionally requires `src\Database\Migrations\20261221_notes_board_owner_profiles.sql` before deploying this backend, followed by Notes. No new variable, dependency, site change or document schema version is needed. This endpoint backs the Notes picker/safe navigation (Boards 2); fresh actual-built-host integration on both site routes remains Boards 3.

`ownerLogin` is nullable public profile metadata, never an access grant, owner selector or copied-URL field. The migration creates a GitHub-user-ID-keyed profile table and seeds validated usernames already stored in grant snapshots, without modifying those grants/documents; reapplication preserves observed profiles. Each successful authenticated Boards request uses its existing signed cookie's login and available `iat` to upsert **only its own actor**, in the same SQL statement as discovery. Query hints cannot choose the profile identity/name. The returned upsert rows make a first observed name available in that same response. Missing profiles remain null; no per-owner GitHub lookup or extra HTTP/SQL round trip is added.

Existing valid sessions already include usernames: users need not sign in again, but must open Boards unless their name was seeded. This is not an eager login/Notes-startup write. An owner who has never been observed and has no saved grant profile keeps the frontend's GitHub-ID fallback. Renames refresh after a newer sign-in cookie and Boards visit; older or unknown-time sessions cannot overwrite dated observations, and unchanged same-session visits do not update profile tuples. Missing/malformed legacy issuance metadata does not revoke an otherwise valid session and uses an earliest observation timestamp. Stored grant snapshots may be stale until superseded. Auth probes and notification contacts remain unchanged/read-only, and the statement still returns only currently authorized boards/ancestors. Missing profile schema/storage is an explicit 503, not a successful fabricated name.

Focused API checks: use the database-free setup below with `--filter 'FullyQualifiedName~NotesBoardsApiTests'`. Real SQL access, role/invitation lifecycle, cross-owner/workspace identity, literal search, paging, move/deletion and metadata-only query-plan checks use `--filter 'FullyQualifiedName~PostgresBoardListing_'` against a **new disposable loopback** `notes_save_test_...` database. They reuse the sharing fixture and its existing migrations; the restricted PostgreSQL role cannot select note bodies. Without the explicit database opt-in those cases skip, rather than claiming database verification.

The original hierarchy-only verification passed 26 API cases, all three PostgreSQL 17.12 cases and the Release compilation. SQL checks cover ordered/readable-only ancestor context, individual parent roles, search/page independence, revocation, one metadata-only statement per page and use of existing grant indexes; they do not claim a production latency benchmark. The owned disposable cluster was stopped/removed afterward. No production SQL, deployment, migration or main-site change was made by that step. Current owner-profile cases additionally cover seeded/missing names, same-response observation from existing sessions, unchanged tuples, stale/legacy ordering, rename/reapplication, actor isolation and unchanged documents.

### Indexed collaborator reads and effective contract

`NotesCollaboratorRepository.cs` owns the grant-list read model; `NotesCollaboratorListingMapper.cs` owns direct/effective response mapping. One SQL statement reads authoritative `notes_board_index` ancestry, active grants and invitation status in the same committed snapshot. It probes document existence using only `user_id`/`workspace_id`; it never retrieves, deserializes or projects document JSON. Existing document/realtime authorization and owner-only grant mutations remain unchanged.

The existing board-index SQL **must be applied before deploying this reader**, and its transactional document trigger must remain enabled. Do not edit the index independently or disable/drop it while this backend is live. Missing SQL objects fail explicitly with `503 storage_unavailable`, never a full-document fallback. Its updated maintenance compares authoritative metadata and touches only changed/missing/deleted boards, as described below. No new table/index or document-schema change is introduced.

`view=effective-v1` returns the typed `ListNotesEffectiveCollaboratorsResponseDto` in `NotesSharingContracts.cs`:

```json
{
  "contractVersion": "notes-effective-collaborators.v1",
  "workspaceId": "default",
  "ownerUserId": 123,
  "boardId": "child",
  "canManageSharing": true,
  "collaborators": [{
    "principalUserId": 456,
    "principalLogin": "octocat",
    "principalAvatarUrl": null,
    "effectiveRole": "editor",
    "grants": [{
      "grantId": "789",
      "role": "editor",
      "isInherited": true,
      "grantingScope": { "boardId": "parent", "boardTitle": "Parent" },
      "canManage": true
    }]
  }]
}
```

Entries deduplicate by principal user ID, not login; overlapping access uses `editor` over `viewer`. The newest active grant's `updatedAt` (then grant ID) supplies the profile. Legacy missing logins/avatars remain `null`, never an invented GitHub identity. Sources remain separate: removing a direct grant does not remove another inherited source. Owners receive the actual grant ID and granting board for each source; revoke that ID with the existing DELETE endpoint, then refresh effective results. Non-owners receive no management controls/IDs (`canManageSharing`/`canManage` false, `grantId` null). `grantingScope` is null when that actor cannot read the ancestor; neither its ID nor title is exposed. Readable source scopes may be shown without implying management access.

Revoked grants and grants linked to non-accepted invitations neither authorize listing nor appear in either response. No `view` means direct-only; Notes opts into effective listing for inherited avatars and granting-source management. Error bodies retain `{ error, message }` (`NotesSharingErrorResponseDto`): 401 unauthorized, 403 forbidden, 400 invalid board/view, 409 document not initialized, and 503 storage unavailable. Full owner/restricted-reader/empty/error examples live in `tests\framework-backend.Tests\Fixtures\notes-effective-collaborators.v1.json` and are checked against real API responses.

**Isolated PostgreSQL evidence:** a disposable loopback PostgreSQL 17 fixture has 100 boards / 1,000 items (901 notes of 2,048 characters), ten effective grants, 5,000 revoked rows for the shared actor and 20,000 unrelated active grants. The selected document's PostgreSQL text representation is 1,903,091 bytes. Measurements exclude one-time document schema initialization:

| Per listing | Before (owner / shared reader) | Indexed reader (both) |
|---|---|---|
| SQL statements | 2 / 3 | 1 |
| Document-body reads / transferred bytes | 1 / 1,903,091 | 0 / 0 |
| Grant rows returned by DB statements | 5 / 5,006 (5,001 authorization + 5 direct) | 10 active ancestor/direct rows |
| Root-plan shared buffer hits, summed across statements | 10 / 420 | 17 |

`EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)` shows the old shared-principal query sequentially scanning all 25,010 grants, returning 5,001 including revoked rows. The new query uses `uq_notes_share_grants_active_scope_principal` for the ten active rows and `idx_notes_board_index_board_id` for the requested board. On this small fixture the planner also scans 100 metadata rows to join source scopes and one document-existence row; **not** document/TOAST content. Existing indexes suffice; no speculative index was added. All sampled data buffers were warm (zero physical reads); these are query/row-access measurements, not production network latency or a p95 promise.

`PostgresCollaborators_QueryPlansAndAccess` captures actual API SQL through Npgsql tracing and emits plans/counts. It also executes that SQL under a transactional probe role granted only document identity columns, verifies it succeeds, and verifies reading `document` is denied. The companion real-PostgreSQL contract test covers owner/shared access, strongest roles/profile selection, hidden/readable ancestors, nullable legacy profiles, source invitation states, revoke/invite/role changes, cross-owner/workspace denial, hierarchy moves and deletion.

Run the coupled unit cases with `dotnet test 'tests\framework-backend.Tests\framework-backend.Tests.csproj' --filter 'FullyQualifiedName~Notes'` after clearing production connection variables as described in [Safe backend verification](#safe-backend-verification). For the two database cases, explicitly set `DATABASE_URL` and `NOTES_TEST_DATABASE_URL` to the **same new disposable** `127.0.0.1` database with a `notes_save_test_` name, then run `dotnet test 'tests\framework-backend.Tests\framework-backend.Tests.csproj' --filter 'FullyQualifiedName~PostgresCollaborators_' --logger 'console;verbosity=detailed'`. They skip without that opt-in and require a fixture superuser to create/roll back the probe role. Never use Railway, credentials from production, or an existing database; dispose of the owned cluster afterward.

### Targeted board-index maintenance (2F.1)

`20261207_notes_board_index_foundation.sql` owns `notes_sync_board_index_for_document` and the existing `notes_refresh_board_index_for_document` trigger. Maintenance extracts IDs, normalized titles, ancestry and depth from the persisted document once, compares those fields with the scoped index and inserts/updates/deletes only differing rows in the document's transaction. No browser change-kind hint skips this check. Unchanged rows are not even selected for upsert, so ordinary content/geometry saves do not update timestamps or acquire their row locks. Renaming an ancestor changes its title row, not all descendant rows; moving its subtree updates every changed ancestry/depth.

`source_document_updated_at` now records the document timestamp when that board's metadata was last indexed; `indexed_at` also stays unchanged on content-only saves. `NotesBoardLinkRepository` joins only the current document identity/timestamp columns to preserve its existing freshness ordering and `SourceDocumentUpdatedAt` result without retrieving JSON. Collaborator authorization remains one indexed SQL snapshot.

**Measured row changes:** disposable loopback PostgreSQL 17.12, `fsync=on`, the same 100-board/901-note/1,903,091-byte fixture used above:

| Save | Before | Targeted maintenance |
|---|---|---|
| Note content | 100 deletes + 100 inserts | **0** |
| Rename board 49 | 100 deletes + 100 inserts | 1 update |
| Move board 49 with child 99 | 100 deletes + 100 inserts | 2 updates |
| Delete that subtree | 100 deletes + 98 inserts | 2 deletes |
| Create a board and child | 98 deletes + 100 inserts | 2 inserts |

Eight warm `EXPLAIN (ANALYZE, BUFFERS, WAL, FORMAT JSON)` rollback samples per version, excluding three warmups and disabling the row-audit trigger for timing, gave median total save execution **127.611 -> 124.471 ms** and maintenance-trigger time **116.648 -> 113.211 ms**. There was no simulated network delay. This small timing difference is not evidence of a substantial latency improvement; the demonstrated benefit is eliminating index write amplification. Full-document JSON/storage and authoritative hierarchy traversal remain costs until the granular phase-4 persistence replacement.

Five cases in `NotesBoardIndexPostgresTests.cs` assert exact row changes and unchanged tuples/timestamps, nested ancestry, new/deleted links, old/new inherited access, misleading content-only hints, rollback/failed writes, concurrent CAS winners, owner/workspace isolation and current link ordering. The link query is traced/explained and succeeds under a role denied document-body access. SQL reapplication repairs missing/stale index metadata without changing document JSON, version, timestamp or `xmin`. With the existing real collaborator and board-link contract cases, **12 tests pass without skips**; Release builds with only pre-existing unrelated warnings.

Run those cases with `dotnet test 'tests\framework-backend.Tests\framework-backend.Tests.csproj' --no-restore --filter 'FullyQualifiedName~PostgresBoardIndex|FullyQualifiedName~PostgresCollaborators|FullyQualifiedName~NotesBoardLinksApiTests'` using the same explicitly supplied **new disposable loopback** database/probe-role setup described above. They must not run against Railway or an existing database.

**Deployment:** through the authorized SQL process, reapply the updated existing `src\Database\Migrations\20261207_notes_board_index_foundation.sql` **before redeploying the backend**; a code deployment alone does not replace PostgreSQL functions. The file installs/replaces maintenance and repairs metadata within one transaction, locking source document rows rather than rewriting them. An old-trigger-to-new-trigger upgrade was separately rehearsed with document version/timestamp/`xmin` unchanged. Schedule a quiet window because these locks can briefly block saves. No new SQL file, data conversion/reset, grant/asset deletion, environment variable or Notes rebuild is required. Retire these focused read-model functions with phase 4's normalized structural rows, not through a permanent compatibility bridge.

### Authorized private assets

The backend supports authenticated private assets in a Railway S3-compatible bucket, accessed only by the backend. Notes can create finalized references behind its separate readiness flag. Bulk legacy conversion is superseded by the operator's explicitly approved future fresh-scope start; existing legacy content stays readable until deliberately removed. Deployment configuration, provider/Linux behavior and coordinated backup readiness must be verified against the actual environment; isolated local tests do not establish those guarantees.

`src\Notes\Assets` separates contracts/configuration, bounded raster validation, concurrency leases, S3 I/O, PostgreSQL reservations, current-reference authorization, document attachment validation, service orchestration and HTTP endpoints. There is no production filesystem, memory-store or data-URL fallback.

#### Provider, ownership and costs

Verified against Railway's [storage bucket documentation](https://docs.railway.com/storage-buckets), [bucket billing](https://docs.railway.com/storage-buckets/billing) and [plan pricing](https://docs.railway.com/pricing/plans):

- Buckets are private, support authenticated S3 PUT/GET, and require public-network access; they cannot use Railway private networking. New buckets normally use virtual-hosted addressing; older buckets may require path style. Use the endpoint, region and addressing mode from that bucket's credentials tab, not an assumed AWS region.
- The Railway project/environment administrator owns provisioning, billing, secret rotation and backup approval. Use separate buckets/credentials for staging and production. Only the backend receives `BUCKET`, `ENDPOINT`, `REGION`, `ACCESS_KEY_ID` and `SECRET_ACCESS_KEY`; never expose credentials in Notes/Astro public variables, logs or browser responses.
- Storage is **$0.015/GB-month**, with fractional aggregate GB-month usage rounded up. Bucket API operations and bucket egress are free. **Backend service egress is $0.05/GB**: uploading to the bucket and proxying bytes to browsers both count. Compute/RAM, independent backups, plan minimums and applicable credits are additional. For example, 10 GB-month retained plus 10 GB uploaded and 50 GB proxied downloads is approximately **$3.15 before those additions/credits**, not a production workload estimate.
- Buckets have no automatic backups/snapshots, object versioning or object locks. Bucket-deletion restoration is limited to 52 hours and is **not** a backup plan. Free/trial/hard usage limits can suspend uploads/reads. Do not enable assets until storage availability, billing ownership and independent recovery are approved.

#### Configuration and limits

ASP.NET configuration section `NotesAssets` maps to these environment variables. `NotesAssets__Enabled` defaults to `false`; enabling without complete valid private S3 configuration produces explicit **503** errors, never local success.

| Variable | Required value/default |
|---|---|
| `NotesAssets__Enabled` | `false`; enable only after the readiness gate |
| `NotesAssets__Endpoint` | Bucket's HTTPS root endpoint, for example `https://t3.storageapi.dev` |
| `NotesAssets__Bucket` | Exact private bucket name |
| `NotesAssets__Region` | Bucket's signing region; default `auto` |
| `NotesAssets__AccessKeyId`, `NotesAssets__SecretAccessKey` | Backend-only secret references selected in Railway |
| `NotesAssets__ForcePathStyle` | `false` for virtual-hosted addressing; follow the credentials tab |
| `NotesAssets__MaxBytes` | 10 MiB per object; manifest bodies have a separate 4 KiB cap |
| `NotesAssets__MaxDimension`, `NotesAssets__MaxDecodedPixels`, `NotesAssets__MaxFrames` | 8192 per dimension, 16,777,216 total frame pixels, 64 frames |
| `NotesAssets__MaxConcurrentWrites`, `NotesAssets__MaxWritesPerActor` | 2 / 2 |
| `NotesAssets__MaxConcurrentReads`, `NotesAssets__MaxReadsPerActor` | 8 / 4 |
| `NotesAssets__MaxOwnerBytes`, `NotesAssets__MaxPendingPerActor` | 1 GiB retained reservations per owner/workspace; 32 unexpired pending/uploaded reservations per actor in that scope |
| `NotesAssets__DeadlineSeconds`, `NotesAssets__UploadLifetimeHours` | 30 seconds per request; 24-hour unfinalized reservation lifetime |
| `NotesAssets__ContentTypes__0` through `__3` | Defaults: `image/png`, `image/jpeg`, `image/webp`, `image/gif`; only subsets of these raster formats are allowed |

Unsafe resource settings fail startup validation. Concurrency is nonqueued and **per backend process**: extra replicas multiply these limits, while PostgreSQL reservation/quota checks remain transactional across replicas. Leases include HTTP response delivery, not just object fetch, so slow consumers cannot accumulate unbounded large response buffers. Requests have cancellable I/O/body deadlines; native frame decoding checks cancellation between frames rather than preempting a frame. Dimensions and the total frame-pixel budget are checked **before pixel allocation**, then every detected frame must fully decode. GIF container descriptors are also checked directly because decoder metadata clips oversized encoded frame bounds to the logical canvas; malformed/incomplete containers and mismatched frame counts fail closed. Choose deployment memory/concurrency and upload deadlines for the expected network speeds.

Untrusted asset decoding uses MIT-licensed **SkiaSharp 4.159.0** with its Linux native dependency included. AWS SDK **4.0.104.12** retains .NET 8-compatible dependencies. The retained Word generator also uses existing SkiaSharp; ImageSharp and the unused WT generator/assets are removed. No license checks or unsupported-framework warnings are suppressed.

**2E.4 image-library consolidation:** `SpriteGlyphs.cs` retains glyph detection/trimming as source rectangles; `WordGenerator` renders those rectangles with [documented SkiaSharp drawing/sampling APIs](https://learn.microsoft.com/en-us/dotnet/api/skiasharp.skcanvas.drawimage), then encodes transparent PNG. Word dimensions/placement and Discord layout remain unchanged. This uses the existing MIT library, not a license bypass or compatibility shim, and needs no new package, environment variable or SQL/bucket change.

Focused verification: use the safe database-free setup below with `dotnet test 'tests\framework-backend.Tests\framework-backend.Tests.csproj' --no-restore --filter 'FullyQualifiedName~WordGeneratorTests|FullyQualifiedName~NotesAssetValidationTests|FullyQualifiedName~NotesShareGrantsApiTests' --verbosity quiet`. Release compilation and Linux-x64 publishing pass; the Linux package retains `libSkiaSharp.so` and the Word sprite but excludes the retired sprite and ImageSharp. Automated tests run on Windows, not deployed Linux. After normal backend deployment, use [the public word generator](https://darketomaly.com/tools/word-generator) to generate/download original and Discord PNGs. Existing Notes upload configuration remains unchanged.

#### Lifecycle and wire contract

All endpoints require the existing shared authenticated session cookie and Notes credentialed CORS. Success is `{ contractVersion: "notes-assets.v1", asset: { assetId, ownerUserId, workspaceId, contentType, byteLength, sha256, state, width, height, expiresAt } }`; finalized `expiresAt` is null. Errors retain `{ error, message }`.

| Endpoint | Behavior |
|---|---|
| `POST /v1/notes/assets` | JSON `{ assetId, workspaceId, ownerUserId?, boardId, contentType, byteLength, sha256 }`; reserve a client-generated UUID, exact size and hexadecimal SHA-256 |
| `PUT /v1/notes/assets/{assetId}/content` | Raw image bytes with matching Content-Type/length/hash; fully validate, persist private S3 bytes, then acknowledge uploaded metadata |
| `POST /v1/notes/assets/{assetId}/finalize` | JSON `{}`; read back and verify retained bytes before committing finalized metadata |
| `GET /v1/notes/assets/{assetId}` | Omit `boardId` for reserving-actor staging status with current upload permission; supply `?boardId={boardId}` for current-reference read authorization, including creators who are now viewers |
| `GET /v1/notes/assets/{assetId}/content?boardId={boardId}` | Finalized bytes only, with a current committed reference in this exact board and current read permission |

UUIDs are permanently bound to owner/workspace/creator/original upload board/type/size/hash. Identical reservation/upload/finalize retries reuse the identity; different content/context returns **409**. Replaying upload after finalization verifies input without overwriting the object; replaying finalize returns the committed acknowledgement. A lost object-store response or failed metadata commit retains retryable state, not a duplicate asset. The object key is deterministic (`notes/v1/{owner}/{assetId}/{sha256}`); clients cannot PUT directly to it.

Owners can stage their first Home image before a document exists. Shared editors must still have edit access to the original upload board; viewers cannot upload, and only the reserving actor can upload/finalize. Long object operations recheck current permission before acknowledgement. Byte reads recheck references/permissions before **and after** fetching bytes, so an observed move/removal/revocation during a held read prevents delivery. Merely knowing an asset ID, owning its original upload board, or retaining an old URL does not authorize a read.

Both owner and scoped document saves validate **new/moved/copied** image `assetId` and group `backgroundAssetId` references. They must name finalized assets in the destination owner/workspace, and the destination must be editable. Owners may attach their own assets; shared actors need an authorized currently unreferenced staged upload or an existing source reference they can currently read. Even the original uploader cannot reattach an asset currently referenced only in an unreadable board using their old upload-board permission. This prevents guessing a private asset into an editable shared board. Unchanged private references outside a collaborator's scope do not require that collaborator to read them. Legacy no-asset saves require no new asset services/storage reads, and existing document CAS/save identities remain intact.

Reads are `private, no-store`; bytes use fixed validated raster MIME, `nosniff` and a sandbox CSP. Permanent public/presigned URLs are not issued or persisted. Common failures include **400** invalid manifests/references, **401** missing session, **403** denied access, **409** conflicting identity/incomplete upload/quota, **410** expired upload, **413** resource limits, **415** invalid raster/type, **429** busy (`Retry-After: 1`), **503** provider/metadata/integrity/configuration failure and **504** deadline exhaustion. A deadline after response headers aborts incomplete delivery rather than substituting success or a different image.

#### Retention, migration and readiness

`src\Database\Migrations\20261212_notes_assets.sql` adds immutable-identity reservation metadata and an owner/workspace quota index; it does not bump the canonical Notes document schema. Apply it through the authorized migration process before enabling assets. Runtime initialization embeds the same additive SQL, following existing Notes repositories.

No object deletion, orphan collection or bucket expiry rule is enabled. Expired/unreferenced reservations still count toward retained-byte quota because bytes may exist after a lost acknowledgement. Finalized assets and metadata remain available for retained document backups. The matching rollback intentionally retains the table/data; it is an application rollback, **not** destructive storage cleanup or a document downgrade.

Before enabling private uploads or relying on asset-only content, obtain provisioning/secret/billing approval, verify actual private Railway PUT/GET/retry behavior and the deployed Linux decoder, and establish independent object backup plus coordinated database/object restore. Preserve object keys, MIME, length and SHA-256; verify every restored document reference against restored metadata/bytes. Database backups alone are insufficient. Do not retire bytes/metadata before all referencing backups expire, and do not roll back to a reader that drops asset references. Further production data migration or cleanup requires separate operational authorization and a resumable migration/recovery rehearsal.

The operator reports daily PostgreSQL backups retained for six days. Expiration of those backup snapshots is expected; it is not an image-deletion rule. Railway volume/database schedules do **not** back up bucket objects, and Railway provides no automatic bucket backup schedule. Independent object copies need a separately managed job/destination, such as separate private storage or an encrypted backup on another machine; no additional Railway environment is required for that. Retain historical objects rather than propagating source deletions, and verify a coordinated restore before relying on asset-only production content. Never apply bucket expiration rules to the application's `notes/v1/` objects.

#### Private-asset deployment and controlled smoke

The canonical document is now schema **2**, adding optional image `assetId` and group `backgroundAssetId`. The frontend's explicit 1-to-2 migration preserves legacy originals without uploading/removing them; there is **no new SQL migration**. Shared subtree saves advance the full owner document's schema without replacing outside content. Both owner and scoped writes reject schema-1/missing-version overwrites of schema-2 documents with **400 `unsupported_document_version`**, while normal current-schema writes, CAS conflicts and exact save replays retain their behavior. Deploy this backend protection before the new frontend.

1. Deploy the backend changes with the already-applied asset migration, complete private S3 configuration and `NotesAssets__Enabled=true`. No S3 credentials belong in the Notes service.
2. Set **`PUBLIC_NOTES_PRIVATE_ASSETS_ENABLED=true` on the Notes service before its build**, then rebuild/deploy Notes. This is a public readiness boolean, not a secret or runtime-only switch. It defaults off; localhost always stays on isolated legacy data URLs. Disabling it in a rebuilt schema-2-capable application stops new private uploads but still renders/preserves existing references. Do not roll back to a reader without asset-reference support.
3. Sign in through the real standalone/iframe application using a disposable board and small PNG/JPEG. Add an image and replace a group background, wait for **Saved**, then reload. Inspect that reserve/raw upload/finalize precede the reference save, that document JSON contains stable IDs rather than new data URLs/Blob/presigned URLs, and that later note edits do not upload the same bytes again.
4. Duplicate/resize/move the image and use undo/redo; verify reload. With a separate legitimately invited viewer/editor, verify authorized shared reads and editor upload, viewer mutation denial, and denied reads after revocation plus refresh. Exercise a controlled failed request/Retry and navigation/Cancel during an upload: one identity/item must survive retry, and late completion must not attach in another board.
5. Record actual Railway object retention/readback and deployed-Linux decoding evidence. Establish independent object copies and rehearse coordinated database/object recovery before trusting asset-only production content. Database snapshot schedules alone do not supply that protection.

Upload finalization is not a document acknowledgement: new references are not remotely readable until committed. Notes uses a scoped in-memory File preview until its covering save acknowledgement, then credentialed Blob reads. Other tabs receiving an unsaved reference may need Retry/revisit after commit. No live collaboration transport, persistent draft/outbox, legacy bulk migration or orphan deletion is enabled. The authenticated production smoke remains operator-run; local mocked results are not provider/deployment verification.

#### Isolated verification

Asset tests cover actual S3 SDK requests against a restartable loopback filesystem-backed **test fixture**, lost-response retry, pixel/frame/encoded-GIF bounds, quotas, current-reference authorization, private moves, held-read revocation, upload/finalize permission changes, HTTP-delivery leases and credentialed preflight. Optional PostgreSQL cases cover concurrent reservations, retention-preserving rollback and metadata/document/object survival across service restarts. These fixtures are not production adapters or proof of Railway durability.

Run `dotnet test 'tests\framework-backend.Tests\framework-backend.Tests.csproj' --filter 'FullyQualifiedName~Asset'` after clearing production connection variables as described in [Safe backend verification](#safe-backend-verification). Database cases require `DATABASE_URL` and `NOTES_TEST_DATABASE_URL` set to the same **new disposable loopback** database with a `notes_save_test_` name; otherwise they skip. Never use production or an existing database. Use the current runner output rather than historical handoff counts; Notes/site checks and production smoke are separate validations.

### Required environment variables for notes auth

- `AUTH_SESSION_SECRET` (must match `framework-site`, minimum 32 characters)

The backend verifies the shared `darketomaly_session` cookie locally (no per-request auth introspection call).

Optional:

- `SESSION_COOKIE_NAME` (defaults to `darketomaly_session`)
- `AUTH_SESSION_VERSION` (integer from 1 to 2147483647, defaults to `1`; must match `framework-site`)
- `GITHUB_API_TOKEN` (optional GitHub token used by `/v1/notes/share/user-suggestions` to raise lookup rate limits; required for public-profile notification email fallback)

### Verified sign-in notification contacts

Apply the additive `src\Database\Migrations\20261218_auth_user_contacts.sql` through the authorized migration process before deploying the site callback integration. It creates only `auth_user_contacts`, keyed by durable GitHub user ID; reapplication preserves existing rows. It does not modify Notes documents, grants, invitation states or schema versions, and sends no email.

`src\Auth\AuthUserContactApi.cs` exposes server-to-server `POST /v1/auth/contact`. The endpoint accepts the shared signed session cookie and no request-body fields. Only a separate signed `notificationContact` observation from the updated GitHub OAuth callback can be stored: a legacy session's `user.email` is not verification proof. Identity and email cannot be supplied by an arbitrary browser JSON body. There is no browser CORS grant, contact-read API, new address field in sharing responses, or OAuth-token storage; success is an empty 204.

The site checks GitHub `/user/emails` on sign-in and selects a primary verified email, then another verified address. A successful check with no verified address stores a null email; failed/denied/malformed checks do not synchronize or clear existing data. The PostgreSQL repository applies only newer signed observation timestamps, protecting refreshed addresses from delayed/replayed older sign-ins. Contacts remain available when users are logged out. Normal session probes are read-only and do not write contacts. Contact-storage failures return explicit 503 feedback to the site, which logs without email/token values and completes sign-in.

`AUTH_SESSION_VERSION` is validated at service startup and embedded in newly issued site session/OAuth-state tokens. An absent token version means 1; only the exact configured version authenticates. Initially deploy both services with version 1 for legacy compatibility. To globally require fresh sign-in, raise the number on **both** services (first bump: `2`) and restart/redeploy them together; later use 3, 4, etc. No auth-secret rotation or Notes frontend setting is needed. Old cookies are rejected on the next authenticated request/session refresh; the existing login-required flow handles this without new redirect/iframe behavior. Old-version OAuth state must restart.

Warn users to save/download pending Notes work before intentional invalidation; unacknowledged page-only edits still lack crash recovery. Do not lower/reuse a version or roll back to an unversioned verifier, which can revive old sessions. Mismatched site/backend versions reject each other's sessions. This is global revocation, not a per-device session store. No production version, database or session is changed by this implementation.

Run the `SessionCookieAuthenticatorTests` and `AuthUserContactApiTests` selectors for isolated auth/API coverage. `AuthUserContactPostgresTests` additionally requires `DATABASE_URL` and `NOTES_TEST_DATABASE_URL` to name the same **new disposable `127.0.0.1` `notes_save_test_...` database**; it checks migration reapplication, durable identity isolation, refresh/clear, concurrent updates and stale-session protection. Never point tests at a deployed or pre-existing database. The site has its own mocked `npm run test:auth` callback tests.

### CORS for notes API

Credentialed CORS for notes document endpoints is restricted to:

- `https://darketomaly.com`
- `https://notes.darketomaly.com`

The auth/document CORS policies expose `Retry-After` so credentialed browser clients can honor server cooldowns.

#### Recurring save failures reported as CORS errors

`Program.cs` registers the strict `NotesCloudSync` policy and runs `UseCors()`. Both document routes in `NotesDocumentApi.Configure` must retain `.RequireCors(NotesCorsPolicyName)`. Credentialed responses must echo the approved origin, not `*`; success, authentication, validation, conflict and storage-error responses all need the same policy. Do not switch Notes to the broader `Website` policy.

Keep earlier repairs distinct:

- The December 8 `/contact` failure happened after email delivery because that endpoint was missing `.RequireCors("Website")`. That backend fix is already present; it is not evidence that document endpoints are missing their policy.
- Earlier long document uploads required the Notes client's UTF-8-size-aware deadline. Small PUTs retain 15 seconds; larger immutable attempts receive an upload allowance capped at 120 seconds. Increasing a client deadline does not repair an API or edge rejection.

On December 19, 2026, public checks of `https://api.darketomaly.com/v1/notes/document` returned **204 for PUT preflight** and **401 for an unauthenticated GET**, both with `Access-Control-Allow-Origin: https://notes.darketomaly.com` and `Access-Control-Allow-Credentials: true`. These observations verify those responses only, not an authenticated save or the cause of the reported failure. No authenticated PUT, database operation or deployment was performed.

Use these read-only PowerShell probes without cookies or tokens:

```powershell
curl.exe --silent --show-error --max-time 20 -D - -o NUL -X OPTIONS 'https://api.darketomaly.com/v1/notes/document' -H 'Origin: https://notes.darketomaly.com' -H 'Access-Control-Request-Method: PUT' -H 'Access-Control-Request-Headers: content-type'
curl.exe --silent --show-error --max-time 20 -D - -o NUL 'https://api.darketomaly.com/v1/notes/document' -H 'Origin: https://notes.darketomaly.com'
```

For the **actual failed save**, inspect DevTools Network, filter `/v1/notes/document`, and distinguish OPTIONS from PUT. Record the status (or failed/pending/cancelled state), elapsed time, request byte count where available, response `error`/`message`, and `x-railway-request-id` / `CF-Ray` when present. Correlate with backend/edge logs at that time. Do not share document contents, request bodies, cookies, authorization headers or credentials.

| Observed failure | Next investigation |
|---|---|
| OPTIONS lacks the approved-origin/credentials headers | Check the actual Origin, selected route policy, deployed backend revision and any edge interception. |
| PUT returns 413 | Compare upload bytes with the effective backend/edge body limit; retained embedded images still enlarge whole-document saves. Do not remove all upload bounds. |
| PUT returns 500/503 | Inspect the corresponding backend exception/storage failure, not only the browser's CORS message. |
| PUT returns 502/504 or an edge-generated error | Inspect backend availability/restarts, resource limits and proxy deadlines. An edge response may never pass through application CORS middleware. |
| PUT returns 401/403 | Check the authenticated session and current scoped permission; CORS must not become an authentication bypass. |
| PUT returns 409 | Preserve local work and follow conflict recovery; do not reset the base version or overwrite the committed document. |
| Fetch only reports failed/cancelled/pending | Capture Network timing and server/edge evidence. JavaScript cannot distinguish a blocked CORS response from every network failure. |

Keep the page open while work is unacknowledged and use the existing authorized JSON recovery Download when available. Do not refresh to diagnose a save failure, treat tab-sync delivery as persistence, use `mode: "no-cors"`, or claim success without the current-scope save acknowledgement.

After an evidenced runtime fix, document the original status/log cause, affected source/configuration, focused regression and required deployment here. Recheck preflight plus authenticated PUT -> Saved -> reload through the original Notes origin and scope. Public preflight/401 checks alone cannot close the incident.

### Database migration

The SQL in `src\Database\Migrations` remains the ordered installation/upgrade contract, not obsolete handoff material. Apply only pending migrations through the authorized migration process:

| Order | SQL file | Runtime/schema consumers | SQL execution consumers |
|---|---|---|---|
| 1 | `20261130_notes_documents.sql` | `PostgresNotesDocumentRepository` supports document, sharing and realtime APIs; the board-index migration references its document primary key | Manual deployment; sharing fixture and save regression below. Runtime `EnsureSchemaAsync` mirrors this schema rather than reading the file |
| 2 | `20261201_notes_sharing_foundation.sql` | `PostgresNotesShareGrantRepository`, `PostgresNotesCollaboratorRepository` and `PostgresNotesBoardListingRepository` read grants and invitation status for authorization/listing; grant mutations use the same tables | Manual deployment; sharing fixture. No runtime file loader or sharing-schema bootstrap |
| 3 | `20261206_notes_sharing_stage3_data_foundation.sql` | `PostgresNotesShareGrantRepository` uses profile/audit columns for create/list/revoke; `PostgresNotesCollaboratorRepository` reads collaborator profiles | Manual deployment; sharing fixture. Requires the sharing foundation |
| 4 | `20261207_notes_board_index_foundation.sql` | `PostgresNotesBoardLinkRepository`, `PostgresNotesCollaboratorRepository` and `PostgresNotesBoardListingRepository`; targeted transactional maintenance of their ancestry/title index | Manual installation/reapplication; sharing and board-index fixtures. Requires the document foundation; no runtime index bootstrap |
| 5 | `20261211_notes_save_identity.sql` | `PostgresNotesDocumentRepository` reads/writes receipts used by `NotesDocumentService` replay checks and `NotesDocumentApi` save identities | Manual deployment; sharing fixture and save regression. Requires the document foundation; runtime `EnsureSchemaAsync` mirrors these additions rather than reading the file |
| 6 | `20261212_notes_assets.sql` | `PostgresNotesAssetRepository` supports `NotesAssetService`, `NotesAssetsApi` and document-reference validation | Manual deployment; runtime `EnsureSchemaAsync` reads the embedded resource; asset PostgreSQL tests exercise that bootstrap through the repository. The SQL table is independent; API authorization still requires document/share services |
| 7 | `20261221_notes_board_owner_profiles.sql` | `PostgresNotesBoardListingRepository` records the authenticated actor's public username and reads nullable owner profiles in the same discovery statement | Manual deployment before the updated backend; sharing/listing fixtures execute it. Requires sharing foundation/stage-3 profile columns; reapplication preserves observed names and existing content. No runtime schema bootstrap |

The execution consumers named above are existing tests, not a migration runner:

- **Sharing fixture:** `NotesShareGrantsApiTests.SeedSharingDatabaseAsync` in `tests\framework-backend.Tests\NotesCollaboratorPostgresTests.cs` reads and executes files 1–5 and 7. Its callers include `PostgresCollaborators_QueryPlansAndAccess` in the same file, the board-listing cases in `NotesBoardListingPostgresTests.cs`, `PostgresCollaborators_EffectiveContractPrivacyAndGrantLifecycle` in `NotesEffectiveCollaboratorPostgresTests.cs` and `PostgresShareEmail_ConcurrentAddsNotifyOnlyOnceAndOnlyAfterCommit` in `NotesShareEmailPostgresTests.cs`.
- **Board-index fixture:** the five `PostgresBoardIndex_...` cases in `NotesBoardIndexPostgresTests.cs` reuse that sharing setup; the reapplication case also executes the updated index SQL twice against existing documents and missing/stale metadata.
- **Save regression:** `NotesDocumentApiTests.PostgresSaveIdentity_MigratesLegacyDataAndDeduplicatesRacingRequests` in `tests\framework-backend.Tests\NotesDocumentSaveRecoveryTests.cs` reads and executes the document foundation, save-identity forward migration and save-identity rollback.
- **Asset PostgreSQL tests:** `NotesShareGrantsApiTests.Asset_Postgres_AtomicallyReservesQuotaAndRetainsExpiredAndRollbackData` and `Asset_RealPostgresAndS3Sdk_RestartPreservesFinalizedAuthorizedBytes` in `tests\framework-backend.Tests\NotesAssetsPostgresTests.cs` initialize assets through `PostgresNotesAssetRepository`; the first also reads and executes the asset rollback.

Runtime document initialization mirrors the document/save-identity additions. The asset repository **embeds and executes** `20261212_notes_assets.sql` as `framework_backend.NotesAssetsSchema.sql`; retain both that source and its project resource declaration. Sharing and board-index SQL must be applied explicitly before deploying their readers. The updated board-index installation/reapplication locks source documents and repairs only index metadata, without rewriting documents; it is still an authorized deployment step, never routine startup/cleanup SQL. Schema-2 frontend documents require no additional SQL migration.

Only two rollback files have current consumers:

| Retained file in `src\Database\Migrations` | Runtime consumer | Current test/retention purpose |
|---|---|---|
| `20261211_notes_save_identity.rollback.sql` | None; never startup SQL | The save regression above executes rollback/reapplication and verifies document JSON/version survive while receipt metadata clears. Retained for that disposable-database regression, not as an application rollback recommendation |
| `20261212_notes_assets.rollback.sql` | None; never startup SQL | `Asset_Postgres_AtomicallyReservesQuotaAndRetainsExpiredAndRollbackData` executes this intentional `SELECT 1` no-op, then verifies finalized metadata and constraints survive. It documents and tests the retention rule: application rollback must not delete metadata or immutable bytes needed by retained documents/backups |

Historical destructive sharing and board-index rollback scripts have been removed: no runtime loader, test or current deployment procedure consumes them. The supported application rollback retains additive schema, the live board-index trigger and private objects. Do not execute the save-identity regression rollback against a live backend: it drops columns that current readers/writers require.

The save-identity migration adds nullable `save_id UUID`, `save_actor_user_id BIGINT` and `save_fingerprint TEXT` columns to `notes_documents`; document JSON, versions and existing rows are unchanged. Runtime schema initialization mirrors the additions. Prefer retaining these additive columns when rolling back the app. Dropping them removes only replay metadata, not notes, and must happen after code requiring them is rolled back.

Recovery tests: `dotnet test 'tests\framework-backend.Tests\framework-backend.Tests.csproj' --filter 'FullyQualifiedName~NotesDocumentApiTests|FullyQualifiedName~NotesShareGrantsApiTests'`. The optional real-PostgreSQL migration/concurrency case requires `DATABASE_URL` and `NOTES_TEST_DATABASE_URL` set to the same disposable database on `127.0.0.1`, with a `notes_save_test_` database-name prefix; otherwise it skips. Never point this test at Railway or an existing database. It verifies legacy-data preservation, eight concurrent identical requests committing once, later-write conflict and rollback/reapplication.

### Safe backend verification

For database-free Notes checks, run from the repository root in a disposable PowerShell process:

```powershell
Remove-Item Env:DATABASE_URL, Env:NOTES_TEST_DATABASE_URL -ErrorAction SilentlyContinue
$env:TEMP = Join-Path (Get-Location) 'obj'
$env:TMP = $env:TEMP
[void][System.IO.Directory]::CreateDirectory($env:TEMP)
dotnet test 'tests\framework-backend.Tests\framework-backend.Tests.csproj' --no-restore --filter 'FullyQualifiedName~Notes' --verbosity quiet
if ($LASTEXITCODE -eq 0) { dotnet build 'framework-backend.csproj' -c Release --no-restore --verbosity quiet }
git --no-pager diff --check
```

The existing `obj` build directory keeps fixture scratch files inside the repository; S3 fixtures delete their own files. Dependencies must already be restored for `--no-restore`. PostgreSQL cases explicitly skip without the test connection opt-in: their SQL dependencies are identified above, but this command does not execute or validate those database migrations/rollbacks. These checks do not start the production bot/API or verify deployed SQL, credentials, private storage or backup recovery.

For actual PostgreSQL checks, supply **identical standard Npgsql strings** in `DATABASE_URL` and `NOTES_TEST_DATABASE_URL`, not PostgreSQL URLs: `Host=127.0.0.1;Port=<owned-port>;Database=notes_save_test_<unique>;Username=<fixture-user>;Password=<fixture-password>;Pooling=false`. Create a new owned disposable database for **each group** below, using only fixture credentials. Never use Railway or an existing database. Independent receipt/sharing fixture classes create/migrate the same tables; a parallel all-class run against one database can collide in PostgreSQL's type catalog. That is a fixture-isolation failure, not evidence of a production save defect.

| Separate fresh database | `dotnet test` filter |
|---|---|
| Sharing/index/link/notification | `FullyQualifiedName~PostgresBoardIndex|FullyQualifiedName~PostgresCollaborators|FullyQualifiedName~PostgresShareEmail|FullyQualifiedName~NotesBoardLinksApiTests` |
| Accessible board discovery | `FullyQualifiedName~PostgresBoardListing_` |
| Save receipt migration/replay | `FullyQualifiedName~PostgresSaveIdentity_` |
| Asset reservation/retention/restart | `FullyQualifiedName~Asset_Postgres_|FullyQualifiedName~Asset_RealPostgresAndS3Sdk_` |

Use the existing test project, `--no-restore` and detailed console logging for query-plan evidence. Dispose only of the owned fixture databases/cluster after checks; do not stop other services on the shared machine.

### Phase-2 verification and live handoff (2F.3)

Backend source is unchanged from 2F.1 commit `598a8d9`. Release build passes with pre-existing unrelated warnings. Database-free Notes tests pass **103**, explicitly skipping ten PostgreSQL cases; the two retained Word-generator cases also pass. Separate new PostgreSQL 17.12 databases pass **12 sharing/index/link, one receipt and two asset cases**, covering all ten skipped database cases. No production SQL, deployment, data reset, dependency or schema change is performed.

The same 100-board/901-note/1,903,091-byte PostgreSQL-text fixture, `fsync=on` and `synchronous_commit=on`, confirms **zero index changes for content/geometry**, then one update/two updates/two deletes/two inserts for rename/subtree move/delete/create. Reapplication leaves document JSON/version/timestamp/`xmin` unchanged. Owner/shared effective reads each execute **one SQL query, zero document-body reads/bytes and ten returned rows**; both plans have 16 buffer hits and zero physical reads (execution samples 0.395/0.223 ms). The prior indexed sample had 17 hits; the pre-index shared path had three queries, one 1.9 MB body, 5,006 returned rows and 420 summed hits.

Eight warm rollback save samples after three warmups give median execution/trigger **100.169/82.031 ms**, compared with 2F.1's **124.471/113.211 ms**. There is no simulated network delay and no new backend optimization; timing variation must not be credited to 2F.3. Eliminated row/body access is the robust result. Full-document JSON storage and hierarchy traversal still remain.

The companion Notes plan owns pooled three-run browser measurements, actual acknowledged Saved timing and the full retirement map. Notes/site builds and the real built `ToolEmbed` integration pass with mocked auth/document APIs, not production OAuth/provider verification. Local completion does **not** clear these rollout gates:

- Notes/site runtime npm audits report five moderate / seven (four moderate, three high) package findings respectively. They are advisories, not verified exploitable application bugs; supported dependency remediation and build/host revalidation remain required. Do not blindly force a suggested downgrade. Backend's transitive NuGet audit reports no indexed vulnerable packages, not complete security assurance.
- Operator-reported private uploads and six-day database snapshots do not prove independent retained object copies or coordinated restore. Job/destination, actual Railway retry/readback, deployed-Linux decoding and reference/hash-verified DB/object recovery remain unverified, not proven absent. Keep historical metadata/bytes; no object expiry/orphan cleanup.
- Current **400 `unsupported_document_version`** protects schema-2 snapshots against downgrade only. Future **409 `collaboration_required`**, exact approved empty-scope activation, transactional stale-writer fencing and repeat activation without resetting accepted live edits remain unimplemented.

Phase 4 must replace activated scopes' `NotesDocumentApi`/service/repository JSON-CAS/latest-receipt writer and JSON-derived board-index trigger with authoritative structural rows, per-note text journal/checkpoints, durable receipts/outbox and recovery epoch. Retain an authorized stale-write rejection boundary and other accounts' data, not a second snapshot writer or reverse live-to-JSON materializer. Retarget `NotesCollaboratorRepository`/`NotesBoardLinkRepository` to live ancestry metadata while retaining effective-sharing contracts/grant storage. Replace JSON-based asset reference/membership traversal in `NotesAssetReferenceValidator`, `NotesAssetReferences` and `NotesAssetAuthorization`; retain immutable asset identities, S3/raster/quota limits and post-I/O ACL checks. Current bootstrap/receipt SQL remains required until that coordinated replacement is verified. No live schema/transport or production activation is added here; phase 4 remains not started. The companion Notes roadmap now schedules mobile parity as phase 3 before live implementation; that planning change requires no backend migration.

## Production rollout checklist (framework-site + framework-backend + notes)

### Environment variables by repo

| Repo | Required | Optional |
|---|---|---|
| `framework-site` | `AUTH_SESSION_SECRET`, `GITHUB_CLIENT_ID`, `GITHUB_CLIENT_SECRET` | `GITHUB_OAUTH_REDIRECT_URI`, `AUTH_COOKIE_DOMAIN`, `AUTH_COOKIE_SECURE`, `AUTH_BASE_DOMAIN` |
| `framework-backend` | `DATABASE_URL`, `AUTH_SESSION_SECRET`; for private assets: `NotesAssets__Enabled=true` and the [private S3 configuration](#configuration-and-limits) | `SESSION_COOKIE_NAME` (defaults to `darketomaly_session`), `GITHUB_API_TOKEN` (optional) |
| `notes` | For private image uploads: `PUBLIC_NOTES_PRIVATE_ASSETS_ENABLED=true` **at build time** | none |

The Notes flag is the only additional variable needed on the Notes service for private uploads; set it before rebuilding/deploying. All bucket credentials and `NotesAssets__*` settings belong on the backend only. Follow the [private-asset deployment and controlled smoke](#private-asset-deployment-and-controlled-smoke) checklist before relying on private assets.

### Migration and deploy order

1. Apply only pending SQL in the order listed under [Database migration](#database-migration); configure backend storage before enabling private assets.
2. Deploy this backend, including schema-2 scoped-save and older-client downgrade safeguards, and validate:
   - `GET /v1/auth/session`
   - `GET /v1/notes/document?workspaceId=default`
   - `PUT /v1/notes/document`
   - `GET /v1/notes/share/grants?workspaceId=default&boardId=<boardId>`
   - `GET /v1/notes/share/resolve-board-link?boardId=<boardId>`
   - `GET /v1/notes/share/user-suggestions?q=dark`
   - `GET /v1/notes/realtime/session?workspaceId=default`
3. Deploy `framework-site` with matching `AUTH_SESSION_SECRET`.
4. Set the Notes build-time flag when enabling private uploads, then rebuild/deploy `notes` after the backend: safe lost-response recovery requires its identity contract. The Notes auth/document request boundary uses 15-second header/body deadlines, eight transient attempts per cycle and Retry-After-aware full-jitter backoff; private asset attempts use 30 seconds. These changes do not provide refresh recovery for unacknowledged edits or cross-user live editing.

The private-asset frontend schema migration needs no additional SQL migration.

### Manual smoke test script

1. Logged-out production visitors see the login-required screen with no private/local fallback content.
2. Login loads cloud-backed notes; confirmed saves survive refresh.
3. Authorized collaborator can open a board/title share link and read scoped content.
4. Unauthorized authenticated accounts see no-access; logged-out visitors see login-required, preserving the shared link.
5. Two same-origin tabs sync immediately with BroadcastChannel, or after successful saving with the bounded storage fallback.
6. Retry one identical acknowledged `saveId`/base/payload and verify no second version increment; after a subsequent write, the old retry returns 409. Use an isolated test document.
7. A second device/browser loads the same committed notes after refresh; cross-user live editing is not enabled yet.
8. Logout hides private notes and disables editing/Home escape. Only localhost development origins use simulated authentication and isolated development storage.
9. If private assets are enabled, complete the disposable-board upload/background/Saved/reload/shared-access checks in the [private-asset smoke checklist](#private-asset-deployment-and-controlled-smoke).

### Observability checklist

- Watch for `401` increases on `/v1/auth/session` and `/v1/notes/document`.
- Watch for `503 storage_unavailable` from DB/connectivity issues.
- Track `409 version_conflict` rate; sustained spikes indicate high contention.
- Alert on repeated `auth_not_configured` responses.

### Rollback plan

1. If migration-related failures occur, roll back backend app version and keep schema (non-destructive additive migration).
2. If endpoint behavior regresses, redeploy previous known-good backend image.
3. If frontend sync fails, roll back `notes` to a schema-2-capable frontend. For private-upload problems, rebuild with `PUBLIC_NOTES_PRIVATE_ASSETS_ENABLED=false`; keep backend storage enabled for existing references. Do not deploy a reader without asset-reference support or downgrade stored documents. Production still requires authentication/cloud persistence; there is no local-notes fallback. Retain the additive save-identity columns unless performing a coordinated schema rollback.
4. Keep `AUTH_SESSION_SECRET` stable during rollback to preserve active sessions.

## Installation
Install via https://api.darketomaly.com/install-discord-bot

## Usage

### Commands
`/darksendmsg` Sends a message by the bot to a specific channel.<br>
`/darkeditmsg` Very useful when you have sent a message but want to edit the attached image. This is only possible with a webhook, and the webhook has the limitation of having a fixed profile picture and name, so it can grow old quickly for pinned/unique messages.<br>

Use `/darkautoreactthumbs` or `darkautoreactlaugh` to have the bot automatically react to messages.

<img width="565" height="185" alt="image" src="https://github.com/user-attachments/assets/78351d0b-5ebe-406b-ad66-516c8ef40942" />

<br>Use `/darksendreactforrolemsg` to send a bot message with automatic emoji reaction. When users click on this reaction, they get assigned or unassigned roles. Up to three roles can be chosen on the command. You can also provide a message id to this command to replace a sent "react for role" message, which updates the message and removes/add the appropriate reactions.

<img width="404" height="256" alt="image" src="https://github.com/user-attachments/assets/dc80c58d-bc19-4ef6-a54e-27efac9eef83" />

<br>Use `darksendvotemsg` to send up to three options to a target channel for users to vote/react for.

<img width="294" height="267" alt="image" src="https://github.com/user-attachments/assets/0e5039fa-2f95-46d4-8cf2-3d6018d06add" />

<hr>

# Discord relays

## Secret
All payloads must provide `channelid` and `secret`. To generate a secret, a discord server admin should use the command `darkgenerateserverkey`.

<img width="542" height="100" alt="image" src="https://github.com/user-attachments/assets/6c5e0931-4ec4-44ba-a961-86450daab493" />

This generates a unique secret string that only server admins can see. This avoids someone from your server abusing the api and redirecting bot messages towards a channel.

## Jira  relay
Sends Jira json data as a formatted embed to a specific discord channel.

<img width="417" height="129" alt="image" src="https://github.com/user-attachments/assets/294e7dd7-17d9-4bda-a609-3113f7def342" />

1. Configure your automations using these specific names:
```
 discord-issue-approved
 discord-issue-created
 discord-issue-ready-for-review
 discord-issue-rejected
 discord-issue-revision
 discord-issue-start
 discord-sprint-completed
 discord-sprint-start
 discord-version-released
 ```
2. All the automations must send this data:
```
 {
    "event": "{{rule.name}}",
    "initiator_display_name" : "{{initiator.displayName}}",
    "issue_key" : "{{issue.key}}",
    "issue_name" : "{{issue.summary.jsonEncode}}",
    "initiator_icon" : "{{initiator.avatarUrls."48x48"}}",
    "version_released" : "{{version.name}}",
    "sprint_name" : "{{sprint.name}}",
    "rejection_reason" : "{{issue.customfield_10044.jsonEncode()}}"
 }
 ```
 3. Configure the automation request url to https://api.darketomaly.com/jira-discord-webhook?channel=XXX&secret=XXX

## Plastic SCM relay
Sends Plastic SCM json data as a formatted embed to a specific discord channel.

<img width="248" height="150" alt="image" src="https://github.com/user-attachments/assets/982f45ae-836d-4cc3-be22-5894532505a2" />

1. On the Unity Dashboard, go to Version control -> Settings -> Integrations -> Webhook -> Add new webhook
2. Set payload url https://api.darketomaly.com/plastic-discord-webhook?channel=XXX&secret=XXX
3. Select which repository you want the webhook to act on. Selecting all repositories also works.
4. Select these events (all "after", not "before"): Branch created, check in, label created and repository created.

## Github relay

<img width="521" height="226" alt="image" src="https://github.com/user-attachments/assets/c4f80da3-fd18-46af-9ec4-59e9a417fe96" />

1. Go to your GitHub repository -> Settings -> Webhooks -> Add webhook.
2.  You can select the desired events, though usually the push event alone is enough.
3.  Select content type as application/json with payload URL https://api.darketomaly.com/git-discord-webhook?channel=XXX&secret=XXX
