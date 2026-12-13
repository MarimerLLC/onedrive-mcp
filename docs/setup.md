# Setup

## 1. App registration (once)

The server signs in with its own Entra app registration, "OneDrive MCP"
(`ecbe9047-2912-484a-912f-eae546352580`), in the `rockylhotka.onmicrosoft.com` directory. It is a
public client (device code flow, no secret) that accepts work/school and personal Microsoft
accounts, with the delegated Graph scopes `Files.ReadWrite`, `User.Read` and `offline_access`.

It already exists. To recreate it, run this from Git Bash, signed in to that directory as a user
who can create applications:

```bash
az login --tenant rockylhotka.onmicrosoft.com --allow-no-subscriptions

az rest --method POST --url https://graph.microsoft.com/v1.0/applications \
  --headers Content-Type=application/json --body '{
  "displayName": "OneDrive MCP",
  "signInAudience": "AzureADandPersonalMicrosoftAccount",
  "isFallbackPublicClient": true,
  "api": { "requestedAccessTokenVersion": 2 },
  "requiredResourceAccess": [{
    "resourceAppId": "00000003-0000-0000-c000-000000000000",
    "resourceAccess": [
      { "id": "5c28f0bf-8a70-41f1-8ab2-9032436ddb65", "type": "Scope" },
      { "id": "e1fe6dd8-ba31-4d61-89e7-88639da4683d", "type": "Scope" },
      { "id": "7427e0e9-2fba-42fe-b0c0-848c9e6a8182", "type": "Scope" }
    ]
  }]
}' --query appId -o tsv
```

The output is the `ClientId`. The three scope IDs are Graph's `Files.ReadWrite`, `User.Read` and
`offline_access`. They are the same in every tenant; check them with
`az ad sp show --id 00000003-0000-0000-c000-000000000000 --query "oauth2PermissionScopes[].{v:value,id:id}"`.

- `requestedAccessTokenVersion: 2` is required for an app that accepts personal accounts.
- `isFallbackPublicClient: true` is the portal's "Allow public client flows" switch, which the
  device code flow needs.
- No admin consent is needed: each account consents to these delegated scopes at its own sign-in.

## 2. Configuration

| Setting | Environment variable | Example |
|---|---|---|
| `OneDrive:ClientId` | `OneDrive__ClientId` | the app ID from step 1 |
| `OneDrive:DataPath` | `OneDrive__DataPath` | `/data` (set by the image) |
| `OneDrive:Accounts:<name>:Tenant` | `OneDrive__Accounts__<name>__Tenant` | `consumers`, `organizations`, or a tenant ID |
| `OneDrive:Accounts:<name>:LoginHint` | `OneDrive__Accounts__<name>__LoginHint` | `rocky@marimer.llc` (optional) |
| `Mcp:RequireApiKey` | `Mcp__RequireApiKey` | `true` (default) |
| `Mcp:ApiKeys:<n>` | `Mcp__ApiKeys__0`, `Mcp__ApiKeys__1` | random, 32+ characters |

Account names are lowercase letters, digits and dashes. Tools take them in their `account` argument.

`LoginHint` decides which identity the server uses when an account's token cache holds more than
one. `signin` refuses an identity that doesn't match it.

For local runs, put the same settings in user secrets:

```bash
cd src/OneDriveMcp
dotnet user-secrets set OneDrive:ClientId <app id>
dotnet user-secrets set OneDrive:Accounts:personal:Tenant consumers
dotnet user-secrets set Mcp:ApiKeys:0 "$(openssl rand -hex 32)"
```

## 3. Sign in each account

Inside the container (or with `dotnet run --project src/OneDriveMcp --` locally):

```bash
kubectl exec -it -n onedrive-mcp deploy/onedrive-mcp -- onedrive-mcp signin personal
```

It prints a code and the address to enter it at, then waits. Sign in with the account's identity.
The token cache is written to `{DataPath}/tokens/<name>.bin`, and the server picks it up on its next
call, with no restart needed.

The other operator commands:

```bash
onedrive-mcp status            # every account and who it is signed in as
onedrive-mcp signout <name>    # forget an account's cached sign-in
```

A tool call on an account that isn't signed in returns an error naming the account and the
`signin` command to run.

## 4. Connect a client

The MCP endpoint is `http://<host>:8080/mcp` (Streamable HTTP). Send the key as
`Authorization: Bearer <key>` or `X-Api-Key: <key>`. `/healthz` needs no key.

`/attachments` stages files for `upload_file` and takes the same key. For RockBot, give the server
this `attachments` block in `mcp.json`, so the model can pass `{ "path": "/rockbot/shared/..." }`
items to `upload_file` and the bridge sends the bytes:

```json
"attachments": {
  "thresholdBytes": 262144,
  "uploadFieldName": "file",
  "endpointPath": "/attachments",
  "outbound": { "paramPaths": ["files[*]"] },
  "inbound": { "tools": ["download_file"] }
}
```

Downloads up to 25 MiB need no configuration: RockBot and mini-RockBot both save the embedded
file that `download_file` returns. The `inbound` entry lets RockBot's model pass
`mode: "save"`: the gateway asks for a stash, fetches it from `/attachments`, and saves it under
its real name, for files up to `Attachments:MaxFileBytes`.

| Setting | Default | |
|---|---|---|
| `Download:InlineMaxBytes` | 25 MiB | largest `download_file` in `file` or `inline` mode (`stash` goes to `Attachments:MaxFileBytes`) |
| `Download:TextMaxBytes` | 256 KiB | largest `read_text_file` |
| `Upload:InlineMaxBytes` | 25 MiB | largest `base64Content` or `write_text_file` text |
| `Upload:SimpleUploadMaxBytes` | 4 MiB | above this, an upload session |
| `Upload:ChunkBytes` | 10 MiB | upload session chunk, a multiple of 320 KiB |
| `Attachments:Directory` | `/staging` in the image | staged files |
| `Attachments:TimeToLive` | 30 minutes | |
| `Attachments:MaxFileBytes` | 256 MiB | |
| `Attachments:MaxTotalBytes` | 1 GiB | |

## 5. Deploy (lhotkalake)

The manifests are in `k8s/`; `k8s/deployment.yaml` lists the steps. Images are built and pushed
by hand at release:

```bash
docker buildx build --platform linux/amd64 -t rockylhotka/marimer-onedrive-mcp:<version> --push .
```

Never push a `latest` tag. A release bumps `VersionPrefix` in `Directory.Build.props` and the image
tag in `k8s/deployment.yaml` in one PR. After merging, build from clean `main`, push, run
`kubectl diff -f k8s/deployment.yaml` (expect only the image line), then `kubectl apply`.

The API key lives only in the `onedrive-mcp-secrets` secret (`api-key`). The mcp-aggregator reads
the same key from its `mcp-aggregator-ai` secret as `ONEDRIVE_MCP_KEY`, and its registration sends
`Authorization: Bearer ${ONEDRIVE_MCP_KEY}`.

## 6. The mcp-aggregator registration

The aggregator registers this server as `onedrive`, at
`http://onedrive-mcp.onedrive-mcp.svc.cluster.local:8080/mcp`. Its skill document is
[`SKILL.md`](../SKILL.md): when the tools change, update the file in the same PR and publish it
with the aggregator's `update_skill`.

