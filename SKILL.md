# OneDrive Skill Guide

Rocky's OneDrive files, for two Microsoft accounts, through one server
(`MarimerLLC/onedrive-mcp`). Every tool takes `account`.

## Pick the account first

| `account` | Identity | Content |
|---|---|---|
| `personal` | `rockyl@outlook.com` (consumer OneDrive) | Personal and family material. Private: don't browse it without a reason tied to the request. |
| `marimer` | `rocky@marimer.llc` (OneDrive for Business) | Marimer LLC business: client work, talks, business documents. |

Route by whose file it is. When unsure, ask rather than searching both. `list_accounts`
shows whether each account is signed in. An account that isn't signed in needs an
operator; you can't fix it, so report it.

## Paths

- Every path is a OneDrive path from the drive root, starting with `/`:
  `/Documents/Reports/q3.docx`. Real spaces, no URL escapes. Never a local disk path.
- Any tool that takes `path` also takes `itemId` instead. IDs come from `list_folder`,
  `search` and `get_item`, and survive renames.
- `search` returns each hit's real `path` when OneDrive reports it. When it's missing,
  call `get_item` with the hit's `id`.

## Reading and listing

- `list_folder` (root by default) returns folders first, then files, at most 200 per page.
  Follow `nextPageToken` with the same account.
- `kind` is `folder`, `file`, `package` (OneNote notebooks) or `other`. `Personal Vault`
  in `personal` is `other`: it's locked, so leave it alone.
- Folder `size` is the recursive total. `personal` is large: `Pictures` is about 130 GB
  and `Documents` has about 60 children. List a specific subfolder rather than walking.
- `read_text_file` returns a small text file (up to 256 KiB) as text for you to read. It
  refuses Office files, PDFs and images.
- `download_file` returns the file itself as an embedded resource (up to 25 MiB). Hosts
  that save files (RockBot, mini-RockBot) put it on disk for you; the bytes don't come
  back as text. Use it for anything you need as a file.
- Bigger files (up to 256 MiB) need `mode: "stash"`, which returns an `attachmentId` to fetch
  from the server's `GET /attachments/{id}`. Only clients that reach the server directly can
  do that; through this aggregator, downloads stop at 25 MiB.

## Writing

- `upload_file` takes `files: [{ name, base64Content }]`. Larger files can be staged with
  the server's `POST /attachments` and sent as `{ attachmentId }`, but only by clients
  that reach the server directly; through this aggregator, use `base64Content`.
- `write_text_file` creates a text file from a string, which is simplest for notes and
  Markdown.
- Nothing is overwritten unless you pass `conflictBehavior: "replace"`. `"rename"` keeps
  both. OneDrive keeps previous versions of replaced files.
- `create_folder` creates missing parents and is safe to repeat. `write_text_file` and
  `upload_file` don't create folders.
- `move_item` moves and/or renames. `copy_item` waits up to 30 seconds and may report
  `inProgress`; check the destination later with `list_folder`.
- `delete_item` sends the item and everything in it to the OneDrive recycle bin. Confirm
  with the user before deleting anything you didn't create in this task.

## Sharing

`create_sharing_link` makes a `view` (default) or `edit` link.

- `marimer` defaults to `organization` scope (people in Marimer LLC).
- `personal` only offers `anonymous`: anyone who has the link can open it, and with
  `edit` can change or delete the item. You must pass `scope: "anonymous"`; ask the user
  first.
- `expiresInDays` (1 to 365) limits the link's lifetime. If a link of the same type and
  scope already exists, it comes back (`reusedExisting: true`) with the requested expiry
  applied, or the call fails and names the live link.

## Errors

Failures are real tool errors (`isError`) with a message that says what to do:
- a missing path ("Check the path with list_folder or search");
- a name conflict ("Pass conflictBehavior 'replace' ...");
- an account that isn't signed in (needs an operator);
- throttling ("Try again in N seconds");
- a gateway error after a change ("check whether it happened before trying again").

Follow the message rather than retrying blindly.
