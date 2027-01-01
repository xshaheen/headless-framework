# Headless.Api.Conformance.Host

A listening ASP.NET Core host that a web client's conformance suite starts and drives over HTTP, in Node and in a browser. Preconditions, idempotency, problem documents, CORS, multipart handling, and the OpenAPI document are the framework's own. Sign-in and refresh are a test-only reference protocol, because the framework issues no tokens. Every store lives in process memory, so the host needs no database.

## Run

```sh
make conformance-host CONFORMANCE_PORT=5310 CONFORMANCE_ORIGIN=http://localhost:5173
```

The host listens on `http://localhost:<CONFORMANCE_PORT>` in the Development environment and admits `CONFORMANCE_ORIGIN` through CORS with credentials. It runs in the foreground until stopped. Pass other settings through `CONFORMANCE_ARGS`, for example `CONFORMANCE_ARGS=--Conformance:AccessTokenLifetime=00:00:02`.

**Verify:** `curl -s -o /dev/null -w '%{http_code}' -X POST http://localhost:5310/problems/conflict` prints `409`.

| Setting (`Conformance:`) | Default | Meaning |
| --- | --- | --- |
| `AllowedOrigin` | `http://localhost:5173` | The one browser origin CORS admits, with credentials; the framework's default exposed headers include `WWW-Authenticate`. |
| `UserName`, `Password` | `conformance`, `conformance-password` | The only account sign-in accepts. Fixture values. |
| `AccessTokenLifetime` | `00:00:05` | Access-token lifetime, validated on the real clock with no skew. |
| `RefreshTokenLifetime` | `01:00:00` | Refresh-token lifetime. |
| `IdempotencyInFlightLease` | `00:00:05` | Bounds the `Retry-After` of an in-flight 409. |

## Endpoints

| Request | Behavior |
| --- | --- |
| `POST /auth/sign-in` `{ userName, password }` | 200 `{ accessToken, tokenType: "Bearer", expiresIn }` and an httpOnly `conformance_refresh` cookie (`Path=/auth`, `SameSite=Strict`). Wrong credentials: 401 problem. |
| `POST /auth/refresh` (cookie) | 200 with a new pair; the old refresh token stops working. Missing or used cookie: 401 problem. |
| `GET /me` | 200 `{ userName }`. An expired token: 401 with `WWW-Authenticate: Bearer error="invalid_token"`. |
| `POST /notes` `{ text }` | 201 with the note and its `ETag`. Needs a bearer token, as every route below except `/problems`. |
| `GET /notes/{id}` | 200 with the note and its `ETag`. |
| `PUT /notes/{id}` `{ text }` + `If-Match` | 200 with a new `ETag`; no `If-Match`: 428 `g:if_match_required`; a stale tag: 412 `g:precondition_failed`. |
| `GET /customers?page=&size=&search=&tags=` | 200 `{ items, page, size, total }`. Every value is optional, `page` defaults to 1, and `tags` repeats. A value of the wrong type: 400. |
| `POST /customers` `{ name, tags }` | 201 with the customer, its `ETag`, and `Location`. |
| `GET /customers/{id}` | 200 with the customer and its `ETag`; an unknown id: 404. |
| `PUT /customers/{id}` `{ name, tags }` + `If-Match` | 200 with a new `ETag`. The id comes from the route and the rest from the body. 428 and 412 as for notes. |
| `POST /customers/{id}/archive` | 204. Reads no body and finishes even when the client disconnects. |
| `POST /customers/{id}/export` | 202 with a `Location` field that names the download, and the export in `data`. Reads no body. |
| `POST /customers/{id}/documents` (multipart `Title`, `Note`, `File`) | 200 `{ customerId, title, note, fileName, length }`. A blank `Note` is `null`; a blank `Title`: 400. |
| `GET /customers/{id}/export` | 200 with the customer as a JSON attachment. |
| `GET /customers/statuses` | 200 `{ items: [{ value, displayName, ... }] }` in the request's language, with `Vary: Accept-Language`. |
| `POST /orders` `{ item, delayMs? }` + `Idempotency-Key` | 201. A repeat with the same key replays the response with `Idempotent-Replayed: true`. A concurrent repeat while `delayMs` holds the first: 409 `g:idempotency_in_flight` with `Retry-After`. No key: 400 `g:idempotency_key_required`. |
| `POST /uploads` (multipart) | 200 `{ contentType, boundary, fields, files[] }` echoing what the server parsed. |
| `POST /problems/validation` `{ name }` | 422 with `errors.name[].code` (for example `g:must_be_not_empty`). |
| `POST /problems/conflict` | 409 with `error.code` `g:concurrency_failure`. |
| `GET /openapi/v1.json` | The OpenAPI document, with every `x-headless-*` client semantics extension: the idempotency key of `POST /orders`, the `If-Match` codes and tag source of `PUT /notes/{id}`, and the declared `g:concurrency_failure` of `POST /problems/conflict`. |
| `GET /problems/rate-limited` | 200 once per host lifetime hour, then 429 `g:rate_limited` with `Retry-After`. |

Error codes and header names come from the served document: `GET /openapi/v1.json` carries them as `x-headless-error-codes` and `x-headless-headers`.
