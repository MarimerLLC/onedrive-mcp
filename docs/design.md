# OneDrive MCP server: design

## Why

RockBot reaches OneDrive through two copies of a third-party Python server
(`MrFixit96/onedrive-mcp-server`, run over stdio behind `mcp-proxy`, one pod per account). That
server moves file bytes through the local disk: `upload_file` takes a `local_path`,
`download_file` writes into a `save_directory`, `generate_share_url` maps a local synced path.
So it only works when the agent and the server see the same disk, and in Kubernetes that means:

- both OneDrive pods mount RockBot's `rockbot-shared` RWX PVC at the same absolute path as the
  agent, with a matching `fsGroup`;
- RockBot carries a `path-prefix` argument guard so `save_directory` can't point anywhere else,
  because a pod-local path quietly succeeds and writes nothing the agent can see;
- mini-RockBot can't use the server at all, because its bridge never shares a disk with the
  sandbox (by design).

It also signs in with Microsoft's first-party Graph Command Line Tools client ID, which we don't
use to get around consent, and its image needs two `sed` patches to fix the token cache.

This server replaces it. **File bytes travel through MCP and HTTP, never through a shared
path.** Every path in this server's API is a OneDrive path.

## Goals

- Work with both RockBot's MCP bridge and mini-RockBot's bridge **without changes to either**,
  using the file conventions they already implement.
- No shared volume. The server's only storage is its own token cache and a temporary area that
  only it uses.
- One deployment serving several Microsoft accounts (work/school and personal), chosen per call.
- Our own Entra app registration, with the narrowest delegated scopes that do the job.
- Tool annotations accurate enough for RockBot's approval gate to tell reads from writes and
  deletes.

Not goals for v1: SharePoint document libraries beyond the user's own OneDrive, other people's
drives ("shared with me"), file conversion (for example Word to PDF), and change notifications.
See [Follow-ups](#follow-ups).

## How files move

Both bridges already handle binary MCP content. The server speaks those existing conventions,
and the bridges need no changes.

### Downloads: an embedded binary resource

`download_file` returns the file as an MCP `EmbeddedResourceBlock` holding
`BlobResourceContents` (`uri`, `mimeType`, base64 `blob`), plus a short text block with the
name, size and OneDrive path.

- **RockBot**: `BinaryResponseCapture` saves every embedded blob to
  `${ROCKBOT_SHARED_PATH}/attachments/` and replaces it with `{path, name, size, mime, note}`.
  No per-server configuration is needed, and the bytes never reach the model's context.
- **mini-RockBot**: `McpResults` returns binary blocks to the client as data to save, and
  `rb mcp call` writes them into the workspace under `inbox/`.

The resource URI is `onedrive://{account}/items/{driveItemId}/{name}`. The item ID is stable
across renames, and the name at the end lets a host keep the original file name. RockBot's capture
names saved files by tool and MIME type today, so the text block carries the name too.

Embedded content goes through JSON-RPC as base64, so it has a size cap (`Download:InlineMaxBytes`,
default 25 MiB). A larger file returns a tool error that gives its size and the cap, and points
to stash mode.

**Larger files: `mode: "stash"`.** The server streams the file from Graph straight into its
staging area (never whole in memory), up to `Attachments:MaxFileBytes` (default 256 MiB), and
returns `{attachmentId, name, mimeType, size, expiresAt}`. The client fetches the bytes with
`GET /attachments/{id}`, whose `Content-Disposition` carries the original file name, then
`DELETE`s it; unfetched files expire with the staging TTL. RockBot's attachment gateway does all
of this when `download_file` is listed under `inbound.tools`: the model passes `mode: "save"`,
the gateway sends `stash` (or `inline` when the model passed a small `sizeHint`), and the model
gets back `{path, name, size, mime}`, with the file saved under its real name. `mode: "inline"`
returns JSON with `base64Content` (inline limit applies). `save` reaching the server means the
host didn't handle it, and is refused with an explanation. mini-RockBot has no stash client, so
it stays at 25 MiB.

Text files the model should read rather than save use a separate tool, `read_text_file`. It
returns the file's text as a plain text block, for files up to `Download:TextMaxBytes` (default
256 KiB) that decode as UTF-8 or UTF-16 with a BOM. A text block rather than an embedded text
resource, because both bridges pass plain text straight to the model. Known binary types (Office,
PDF, images, archives) are refused before downloading. Keeping "read it" and "save it" as two
tools is clearer for the model than one tool with a mode.

### Uploads: inline base64 or a staged attachment

`upload_file` takes an array of file objects, the shape RockBot's attachment gateway rewrites:

```json
{
  "account": "personal",
  "folder": "/Documents/Reports",
  "files": [ { "name": "q4.xlsx", "base64Content": "..." } ],
  "conflictBehavior": "fail"
}
```

Each item carries either `base64Content` or `attachmentId`.

- **RockBot**: the model passes `{ "path": "/rockbot/shared/..." }`. The gateway, configured with
  `paramPaths: ["files[*]"]`, reads the file and sends `name` plus `base64Content` when it is
  under its threshold. At or above the threshold it uploads to `POST /attachments` (multipart,
  field `file`) and sends `attachmentId`.
- **mini-RockBot**: a script in the sandbox base64-encodes a workspace file into the arguments of
  `rb mcp call`, so the bytes never pass through the model.

`POST /attachments`, `GET /attachments/{id}` and `DELETE /attachments/{id}` follow Adjutant's
endpoints (`201` with `{attachmentId, name, contentType, size, expiresAt}`, `404` when unknown or expired)
and sit behind the same authorization as `/mcp`. Unlike Adjutant's in-memory store, staged files
go to a disk-backed temporary area (`emptyDir`) with a time-to-live (default 30 minutes), a
per-file cap (default 256 MiB) and a total cap (default 1 GiB). An `attachmentId` is consumed
when an upload uses it. With an `attachmentId`, `name` is optional and defaults to the file name
sent with the multipart upload, because RockBot's gateway replaces `path` with `attachmentId`
alone. The store's index is in memory, so a restart forgets staged files and deletes them.

An item that still has a `path` when it reaches the server (a host that doesn't convert local
paths) is refused with a message saying to send `base64Content` or `attachmentId`. Every item is
checked before anything is uploaded.

To Graph, files up to 4 MiB go up in a single `PUT .../content`. Larger files use an upload
session (`createUploadSession`), streamed from the staged file in 10 MiB chunks, a multiple of
the required 320 KiB.

`write_text_file` covers the common case of text the model wrote itself, such as a Markdown note.
It takes `content` as a plain string, with no base64.

## Accounts and sign-in

Accounts are configured, not discovered:

```json
{
  "OneDrive": {
    "ClientId": "<our app registration>",
    "Accounts": {
      "personal": { "Tenant": "consumers" },
      "marimer":  { "Tenant": "organizations", "LoginHint": "rocky@marimer.llc" }
    }
  }
}
```

- Each account has its own MSAL `IPublicClientApplication` and its own token cache file under
  the data volume (`/data/tokens/{account}.bin`). On Linux in a container there is no keyring, so
  the cache file is unencrypted on a volume only this pod mounts, as Adjutant does today.
- **Sign-in is the device code flow**, started from the CLI inside the pod:
  `kubectl exec -it deploy/onedrive-mcp -- onedrive-mcp signin marimer`. It prints the code, waits
  for completion, and writes the cache. Tokens refresh silently after that.
- A tool call on an account that is not signed in, or whose refresh token has expired, returns a
  tool error that names the account and the command to run. It never returns an empty result.
- `account` is required on every tool when more than one account is configured. With exactly one
  configured, it may be left out. `list_accounts` returns the names, tenant type and sign-in
  state.

**App registration.** "OneDrive MCP" (`ecbe9047-2912-484a-912f-eae546352580`) in the
`rockylhotka.onmicrosoft.com` directory, where Adjutant's registrations also live. It is separate
from Adjutant's, so a problem with one doesn't spread to the other:

- supported accounts: any organizational directory and personal Microsoft accounts;
- public client flows enabled (device code), with no secret;
- delegated scopes `Files.ReadWrite`, `User.Read` and `offline_access`.

`Files.ReadWrite` covers the user's own drive only. Items other people shared need
`Files.ReadWrite.All` and are a follow-up.

## Serving MCP

- ASP.NET Core on .NET 10, `ModelContextProtocol.AspNetCore` (same major version as RockBot and
  mini-RockBot), Streamable HTTP at `/mcp`, and `/healthz` for probes.
- **Inbound authorization**: an API key (`Authorization: Bearer <key>` or `X-Api-Key`), required by
  default. Keys live in a Kubernetes secret. Both bridges hold the key; the model never sees it.
  MCP OAuth (as Adjutant added in #116) can come later if the server is exposed beyond the
  cluster.
- **Graph access**: a typed `HttpClient` against `https://graph.microsoft.com/v1.0` with
  `System.Text.Json`, not the Microsoft Graph SDK. About a dozen endpoints are used, and plain HTTP
  makes streaming uploads and downloads simple and keeps the image small. Throttling (`429`, or
  `503` with `Retry-After`) is retried for any request, honoring `Retry-After` up to 30 seconds. A
  bare `503` or `504` is retried only for reads, because it can arrive after a create or copy has
  already happened. A failed upload-session chunk is retried from wherever the session says it
  is, so a chunk that landed despite an error isn't sent twice.
- **Errors**: Graph failures become `isError: true` results with an actionable message (not
  found, name conflict, not signed in, quota exceeded, throttled). A success body never carries
  an error. RockBot already has to compensate for servers that do that.
- **Results**: compact JSON in one text block. There is no `structuredContent` copy, so the
  result isn't duplicated in context.

## Tools

Items are addressed by `path` (relative to the drive root, starting with `/`) or by `itemId`.
Every tool that takes one accepts either.

| Tool | Does | Annotations |
|---|---|---|
| `list_accounts` | Configured accounts and their sign-in state | read-only |
| `list_folder` | Children of a folder: name, id, kind, size, modified, MIME. Paged with `top` and an opaque `pageToken` | read-only |
| `get_item` | Metadata for one item, including `webUrl` and parent path | read-only |
| `search` | Drive search by name and content (`/search(q=…)`), paged | read-only |
| `read_text_file` | Text content of a small text file, for the model to read | read-only |
| `download_file` | The file as an embedded binary resource (see [Downloads](#downloads-an-embedded-binary-resource)) | read-only |
| `upload_file` | One or more files into a folder; `conflictBehavior`: `fail` (default), `replace`, `rename` | write |
| `write_text_file` | Create or replace a text file from a string | write |
| `create_folder` | A folder (and any missing parents) | write, idempotent |
| `move_item` | Move and/or rename an item | write |
| `copy_item` | Copy an item; waits for Graph's async copy up to a timeout, then returns the monitor state | write |
| `delete_item` | Delete an item to the OneDrive recycle bin | **destructive** |
| `create_sharing_link` | A `view` or `edit` link; `scope` is `organization` (default for work accounts) or `anonymous`, with optional expiry | write, open-world, not idempotent |

Notes:

- `conflictBehavior` defaults to `fail`, so nothing is overwritten unless the caller asks for it.
  `upload_file` and `write_text_file` are not marked destructive even with `replace`, because
  OneDrive keeps the previous version. `delete_item` is the only destructive tool.
- `copy_item` waits up to 30 seconds for Graph's background copy, polling the monitor URL without
  the token, then reports `inProgress` if it hasn't finished.
- An `anonymous` link is the way data leaves the account, so it is marked open-world for the
  approval gate. Personal Microsoft accounts don't support `organization` scope, and the tool says
  so instead of failing with Graph's error. On a personal account `scope` has no default: the
  caller must pass `anonymous`, so a public link is never created by leaving the argument out.
  Whether an account is personal comes from its `Tenant` (`consumers` or the personal-account
  tenant ID) or, failing that, from the signed-in identity's home tenant.
- Graph returns an existing link of the same type and scope instead of a new one, ignoring a
  requested expiry. The tool lists the item's permissions first and reports `reusedExisting` when
  the permission ID was already there or Graph answered `200`. A requested expiry is then applied
  to the reused link with a PATCH and confirmed by reading the permission back, because Graph v1.0
  documents only `roles` as updatable (personal OneDrive accepted it in testing; work accounts may
  not). If OneDrive refuses or keeps the old expiry, the call fails and names the link that is
  still active. The tool is not marked idempotent: each call with `expiresInDays` counts from now. The drive root can't be shared, by path or by item ID. Anonymous
  links carry a note saying who can open them, or change them for `edit`. Removing a link is not
  offered yet; deleting the item removes its links.
- Tool descriptions state that paths are OneDrive paths, and that `download_file` saves the file
  for the host while `read_text_file` returns its text.

## Deployment

- Image `docker.io/rockylhotka/marimer-onedrive-mcp:<version>`. It is built and pushed by hand at
  release, as Adjutant's is. The old image name `rockylhotka/onedrive-mcp` is deliberately not
  reused: the current pods pull `:latest` with `Always`, and a new `latest` would replace them by
  accident.
- Namespace `onedrive-mcp` on lhotkalake. Plain manifests in `k8s/` applied with
  `kubectl apply`, as Adjutant is, never applying the secret file.
- One `Deployment` (one replica), one small RWO PVC for `/data` (token caches), and an `emptyDir`
  with a size limit for staged attachments. It does not mount `rockbot-shared`.
- Service `onedrive-mcp.onedrive-mcp.svc.cluster.local:8080`. It can reach the tailnet later
  through the Tailscale operator if mini-RockBot runs off-cluster.

## Migration

1. Deploy beside the old servers and sign in `personal`. `marimer` follows once the Marimer
   tenant's SharePoint service is enabled again; it has been disabled since 2026-09-28, so its
   OneDrive fails today whichever server is used.
2. Add it to RockBot's `mcp.json` as `onedrive`, with `headers` for the key and this
   `attachments` manifest (no `inbound` section is needed, because downloads use capture):
   ```json
   { "thresholdBytes": 262144, "uploadFieldName": "file", "endpointPath": "/attachments",
     "outbound": { "paramPaths": ["files[*]"] } }
   ```
   Check list, read, download, upload (small and over the threshold), and rename/delete
   approvals.
3. Add it to mini-RockBot's `config/bridge.json` and check the same flows through `rb mcp call`.
4. Cut over: remove the `onedrive-marimer` and `onedrive-personal` entries, and their
   `path-prefix` guard, from RockBot's `mcp.json`. Remove the two Fleet bundles in
   `lhotkalake-k8s/fleet/onedrive/` and `docker/onedrive-mcp/`. The bundles set
   `keepResources: true`, so the deployments, services and data PVCs are then deleted by hand,
   after checking that Fleet won't reinstall them. Archive the unused fork
   `rockfordlhotka/onedrive-mcp-server`.

## Phases

Each phase is one PR.

1. **Skeleton**: solution, `Directory.Build.props`, Dockerfile, CI (build and test), `/healthz`,
   `/mcp` with API-key authorization, account configuration, MSAL token cache, the `signin` CLI
   and `list_accounts`.
2. **Read tools**: `list_folder`, `get_item`, `search`, `read_text_file`, `download_file`.
3. **Write tools and `/attachments`**: `upload_file` (single PUT and upload session),
   `write_text_file`, `create_folder`, `move_item`, `copy_item`, `delete_item`.
4. **Sharing**: `create_sharing_link`.
5. **Deploy and cut over**: `k8s/` manifests, release 1.0.0, then the [Migration](#migration)
   steps, which change the RockBot and lhotkalake-k8s repos in their own PRs.
6. **Large downloads** (done in 1.1.0): `mode: "stash"` and `mode: "inline"` on `download_file`;
   see [Downloads](#downloads-an-embedded-binary-resource). mini-RockBot has no stash client yet,
   so it is a follow-up there.

Tests: unit tests for path and item addressing, conflict handling, upload chunking and the
attachment store. Endpoint tests run against a fake Graph `HttpMessageHandler`. A manual live
check against the personal account is done before each release.

## Follow-ups

- Change notifications: expose folders as MCP resources and use Graph delta queries, so RockBot
  and mini-RockBot watches can follow a folder.
- "Shared with me" and other drives (`Files.ReadWrite.All`), and SharePoint document libraries.
- MCP OAuth for exposure beyond the cluster, and sign-in through an MCP URL elicitation
  (RockBot handles `-32042` since #883) instead of `kubectl exec`.
- Convert on download (`?format=pdf`) for Office files.
- An `rb` helper in mini-RockBot that turns a workspace file into `base64Content`, if scripts
  find encoding it themselves clumsy.

## Decisions

Settled in review of PR #1 (2026-12-12):

1. **App registration home**: first decided as the Marimer tenant, then changed to the
   `rockylhotka.onmicrosoft.com` directory, beside Adjutant's two registrations. That keeps it
   independent of the Marimer tenant's future. Created 2026-12-12 as "OneDrive MCP",
   `ecbe9047-2912-484a-912f-eae546352580`.
2. **Inline download cap**: 25 MiB for now. Larger files are wanted, so phase 6 (stash
   downloads) is planned work, not optional.
3. **Accounts**: `personal` and `marimer`. Adding one later is a configuration change plus a
   sign-in.
