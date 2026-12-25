# AgentHub: shared contract

AgentHub lets a company run Claude Code, Codex and Antigravity for its staff on one Linux server.
Each employee gets a private container that runs the unmodified T3 Code server (web UI for the
CLIs). A panel manages people, API connections, limits and usage. A gateway meters every model call.

UI language: Persian, RTL. Code, comments, API: English. Error `message`s shown to people: Persian.

## Rules that are not negotiable

1. **Shared use = API connections.** The hub never stores, copies, pools or rotates claude.ai /
   ChatGPT / Google account logins. There is no field for a session token anywhere.
2. **Own subscription** = a CLI signed in by the account owner on that machine. The hub forwards the
   `Authorization` header it receives, never writes it to disk, database or log, and only counts and limits.
3. CLIs are installed unmodified. No login method is removed.
4. Prompts and replies are never stored or logged. Usage rows hold counts only.
5. The runner is the only process with the Docker socket. It is on an internal network with the hub only.
6. Everything that must survive a server move lives under one directory (`DATA`).

## Processes

| Process | Port | Notes |
| - | - | - |
| hub (`AgentHub.Web`) | 8080 | panel, API, gateway, reverse proxy to workspaces |
| runner (`AgentHub.Runner`) | 8090 | Docker control, header `X-Runner-Token` |
| workspace `ah-ws-{username}` | 3773 | `t3 serve --host 0.0.0.0 --port 3773`, one bridge network per user |
| caddy | 80/443 | TLS for PortalHost and WorkHost, both to hub:8080 |

`DATA/hub/` (hub.db, keys/ for DataProtection), `DATA/workspaces/{username}/home` (bind mounted to `/home/dev`), `DATA/caddy/`.

## Hosts

* `PortalHost`: panel `/`, API `/api/**`, gateway `/gw/**`.
* `WorkHost`: every path goes to the signed-in user's own container. Cookie `ah_work` (HttpOnly, Secure
  when https, SameSite=Lax), independent of the panel cookie, so code running in a workspace origin can never
  call the panel API. Handoff: panel `POST /api/workspace/open` -> `{ url }` = `{WorkHost}/__hub/start` -> hub
  sets `ah_state` and redirects to panel `/open?state=...` -> `POST workspace/open?state=...` -> `{ url }` =
  `{WorkHost}/__hub/enter?ticket=...` (single use, 60 s, valid only with the same `ah_state`, so a ticket sent
  to a colleague is worthless) -> hub sets `ah_work`, asks the runner for a pairing link, redirects to T3's `/pair#token=...`.
  The proxy strips every `ah_*` cookie before forwarding and overwrites `X-Forwarded-*`. WebSockets must pass.
* Unknown Host -> 421.

## Gateway `/gw`

| Path | Mode | Upstream |
| - | - | - |
| `/gw/anthropic/v1/messages`, `/v1/messages/count_tokens`, `/v1/models`, `HEAD /api/hello` | ApiPool | Anthropic-format connections |
| `/gw/openai/v1/responses` (and sub-paths), `/v1/chat/completions`, `/v1/models` | ApiPool | OpenAI-format connections |
| `/gw/gemini/v1beta/models/{model}:{generateContent,streamGenerateContent,countTokens}`, `/v1beta/models` | ApiPool | Gemini connections |
| `/gw/sub/anthropic/v1/...` | OwnSubscription | `https://api.anthropic.com`, caller's `Authorization` forwarded |
| `/gw/sub/codex/...` | OwnSubscription, experimental | `https://chatgpt.com/backend-api/codex/...`, caller's `Authorization` forwarded |

Hub key: ApiPool accepts it in `Authorization: Bearer`, `x-api-key`, `x-goog-api-key` or `X-AgentHub-Key`.
OwnSubscription accepts it ONLY in `X-AgentHub-Key` (removed before forwarding). A caller's credential
header is never forwarded in ApiPool mode, and a hub key is never sent upstream.

Order: key -> user/device active and mode allowed -> admission (open requests per user, 384 MB of bodies hub-wide) ->
body -> limits for every model it names, tools included -> per-user slot -> global slot -> device and limits again -> connection choice -> stream through -> record usage. Any body field or `anthropic-*` header not understood is passed on unchanged, but
duplicate or oddly cased `model`, `stream`, `stream_options` and `background` are refused, streamed chat completions always ask for
usage, and from a Gemini query only `alt` is kept. When the client leaves, the hub reads on for at most 3 s to learn the real usage.
Failover to the next connection only before response headers are sent, on connect error, 401/403, 408, 429, 5xx
(429 honours `retry-after` as the cooldown). OwnSubscription never fails over.
Pauses: 401, 402 (also Anthropic's "credit balance is too low" and Gemini's `API_KEY_INVALID`, both sent as 400) and failed
DNS/connect/TLS pause the connection. Everything else pauses only that model there, and 403, 408 and 5xx only when another connection
answered the same request; these pauses are in memory and `lastError` names the model.
Own refusals: `hub_busy` 503, `too_many_requests` and `queue_timeout` 429 (retryable), `request_not_sendable`, `model_mismatch`,
`invalid_body`, `background_not_supported` 400.
Limit refusals: HTTP 429 with `x-should-retry: false`, the provider's own error JSON shape, message with the rule, and reset time.
`model_blocked` and `price_unknown` are 403.

## Panel API `/api` (JSON camelCase, enums as numbers, times ISO UTC)

Cookie `ah_session` (HttpOnly, SameSite=Strict). With https every hub cookie is named `__Host-ah_*`. Every non-GET needs header `X-Requested-With: agenthub`.
Errors: `{ "error": "code", "message": "متن فارسی" }`, 400/401/403/404/409.

Anonymous / self:
* `POST auth/login {username,password}` -> `Me`; `POST auth/logout`; `GET auth/me` -> `Me`
* `POST auth/password {current,next}` (min 10 chars). While `mustChangePassword`, every other call is 403 `password_change_required`.
* `Me = {id,username,displayName,role,mustChangePassword,hasWorkspace,portalUrl,workHost,timeZone,monthCalendar,weekStart}`
* `GET my/limits` -> `LimitState[]`; `GET my/usage?from&to` -> `UsageReport` (only self)
* `GET workspace` -> `{enabled,state,startedAtUtc,cpuPercent?,memoryUsedMb?,diskUsedMb?,cpuLimit,memoryMb}`; `POST workspace/start`; `POST workspace/stop`; `POST workspace/open?state=` -> `{url}`
* `GET my/devices` -> `Device[]` (no key)

Admin:
* `GET/POST users`, `GET/PUT/DELETE users/{id}`, `POST users/{id}/password {password}` (sets mustChange).
  `User = {id,username,displayName,role,isActive,groupId,maxConcurrentRequests,createdUtc,lastLoginUtc,workspace:{enabled,cpuLimit,memoryMb,state,cpuPercent?,memoryUsedMb?,diskUsedMb?}|null}`.
  `cpuPercent` is the share of the workspace's own CPU limit (0-100). The three are null while not measured, never 0; disk is also given for a stopped workspace.
  Create body: `{username,displayName,password,role,groupId,maxConcurrentRequests,workspace:{enabled,cpuLimit,memoryMb}|null}`.
  Creating a workspace also creates its Device (kind 1). Delete = refuse unless `?confirm={username}`; removes container, keeps files on disk and usage history. The last active admin cannot be removed or demoted.
* `POST users/{id}/workspace/start|stop`, `PUT users/{id}/workspace {enabled,cpuLimit,memoryMb}`
* `GET/POST groups`, `PUT/DELETE groups/{id}` `{id,name,userCount}`
* `GET devices?userId`, `POST devices {userId,name,allowApiPool,allowOwnSubscription}` -> `{device, key}` (key once),
  `PUT devices/{id} {name,allowApiPool,allowOwnSubscription,isActive}`, `POST devices/{id}/rotate` -> `{device,key}`, `DELETE devices/{id}` (kind 2 only).
  `Device = {id,userId,username,name,kind,keyPrefix,allowApiPool,allowOwnSubscription,isActive,createdUtc,lastSeenUtc}`
* `GET/POST connections`, `PUT/DELETE connections/{id}`, `POST connections/{id}/test` -> `{ok,status,message,latencyMs}` (lists models; no paid call).
  `Connection = {id,name,provider,baseUrl,keyHint,priority,enabled,modelPatterns,modelMap:{},groupId,priceMultiplier,cooldownUntilUtc,lastError,lastErrorUtc}`; write body has optional `apiKey` (write only).
* `GET/POST limits`, `PUT/DELETE limits/{id}`: entity fields. `GET limits/states?userId` -> `LimitState[]`; `GET limits/states/all` -> `[{userId, states: LimitState[]}]` for active users
* `GET/POST prices`, `PUT/DELETE prices/{id}`: entity fields
* `GET usage?from&to&userId&groupId&deviceId&provider&model&mode` -> `UsageReport`
  `UsageReport = {totals:Row, byUser:Row[], byModel:Row[], byUserModel:Row[], byDevice:Row[], byConnection:Row[], daily:Row[]}`,
  `Row = {userId?,username?,displayName?,deviceId?,deviceName?,connectionId?,connectionName?,provider?,model?,mode?,day?("yyyy-MM-dd" in the settings zone),requests,inputTokens,outputTokens,cacheReadTokens,cacheWriteTokens,totalTokens,costUsd,unpricedRequests,estimatedRequests}`.
  API cost and subscription list-price equivalent are never summed: `costUsd` = ApiPool only, `subscriptionEquivalentUsd` separately in every Row.
  `GET usage` may be a few seconds old: a report is reused for 20 times as long as it took to build (3 to 60 s), and dropped at once when an admin changes anything. `my/usage` and the CSV are always fresh.
* `GET usage/export.csv` same filters, one line per user+device+model+day (UTF-8 BOM, formula-safe)
* `GET/PUT settings` -> `HubSettings`; `GET host` -> `HostStatus` + `{running,queueLength,inFlight}`; `GET audit?take&before`

## Counting

Tokens for a `Tokens` rule and `totalTokens` = input + output + cache read + cache write.
Everyone/Group rules apply to each user separately. Windows: FiveHours rolls; Day/Week/Month follow the calendar in Settings.
A request billed on two models has a row for each; the further one has `HttpStatus` -1 and does not count as a request.
A request already in flight may finish past the limit; the next one is refused.
