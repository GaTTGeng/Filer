# Bundled OpenList gateway

The Windows package builds OpenList v4.2.10 from upstream source commit
`7c26f1012c2951441233dce4ef309753fc76165d`. The corresponding source starts at
[OpenList v4.2.10](https://github.com/OpenListTeam/OpenList/tree/7c26f1012c2951441233dce4ef309753fc76165d)
and [OpenList Frontend v4.2.10](https://github.com/OpenListTeam/OpenList-Frontend/tree/v4.2.10).
This directory contains the Filer-specific patch and the build input script.
OpenList is distributed under AGPL-3.0; the Windows package carries its license
separately from the Filer license.

For Google Drive HTTPS destinations, Filer's bundled gateway asks WinHTTP to
select the first Windows route for each HTTPS origin. Direct is used only when
Windows chooses it; a failed lookup does not silently retry direct. The
Windows lookup doesn't receive the request path, file IDs or OAuth query data.
An explicit gateway proxy or inherited HTTPS/ALL proxy remains authoritative.
Other destinations keep the existing OpenList proxy selection and certificate
validation. Installed third-party OpenList binaries do not have this hook.

## Google Drive cold-start recovery

For existing managed Google Drive mounts, the desktop starts its loopback
token broker before it launches the bundled gateway. The gateway uses the
current address while loading a saved Filer-managed mount, and persists it
through normal driver initialization without changing the account or handle.
The address is passed only to the bundled child process, never inherited from
the parent environment and never written to feedback. Both addresses must be
loopback broker URLs, and the managed mount and handle must match Filer's
format; externally configured Google Drive mounts are left alone.

## Safe gateway diagnostics

With `FILER_GATEWAY_DIAGNOSTICS=1` on the managed child process, the shared
Resty and HTTP transports emit a one-line diagnostic on stderr. It uses
only fixed labels and bounded integers. The host must discard unknown lines
and validate every field; ordinary gateway output must never be attached.

```text
FILER_GATEWAY_V1 <stage> <operation> <target> <route> <failure> <status> <elapsedMs> <sequence>
```

For example, `response list api proxy http 403 184 12` means a Google
Drive file listing reached the HTTP response stage via a proxy. In contrast,
`proxy list api proxy http 407 21 12` indicates a failed proxy CONNECT.
A driver rejection or a read error can follow even HTTP 200, sharing the
original request sequence. This number belongs to one gateway process;
it is not an account or device ID and is never transmitted upstream.
A zero status means there was no HTTP status. Durations are capped at
600,000 ms. Regular successful transfer records are sampled (8/second,
burst 16 per transport); errors, listings and refreshes are not sampled.

The four managed presets (Google Drive, OneDrive, Baidu and Aliyun) report
allowlisted provider failure categories. Other shared-client destinations
use a generic label; drivers using their own HTTP stacks may have no
transport events. The gateway never emits URLs, paths, query strings,
proxy addresses, headers, bodies, provider messages or raw errors in this
diagnostic format. No TLS or routing policy is changed.

## Managed Google Drive uploads

OpenList 4.2.10 initializes the admin with web uploads and WebDAV reads, not
general WebDAV management. For a writable Google mount the desktop signs a
grant bound to the storage ID and mount root with a random per-process key.
Only the bundled child receives that key. The gateway removes it from the
environment when installing its WebDAV handler. In addition to normal Basic
authentication, the scoped PUT/MKCOL path requires the bootstrap admin,
loopback peer and listener, local database, and a single matching managed
Google Drive. Stored permissions, read-only mounts and other verbs are not
changed. No manual database, account or cloud service changes are needed.

At mount or gateway rebind, Filer reads the local managed account's
`/api/me` DAV permissions without changing them. No management permission
means read-only, except for the matching bootstrap account with a scoped
Google grant (PUT/MKCOL only). A missing or unrecognized permission response
leaves browsing available but does not advertise writes. An already
configured DAV-management account keeps its normal operations; the gateway
and remote service still authorize every request. Remount after changing
account permissions. Custom direct WebDAV mounts do not use this check.

Managed uploads keep the original HTTPS resumable session URI, send a known
length per chunk and require an exact intermediate acknowledgement or a
completed file response. A missing or inconsistent acknowledgement fails
the transfer rather than advancing to the next chunk.

## Reconnecting saved mounts

A running local gateway does not by itself mean a cloud directory is
readable. Reconnecting a managed volume, restoring one at startup or
from the tray, or switching it to a new gateway port requests a read-only
WebDAV depth-1 listing of its configured root. A valid empty directory is
enough; a successful response for a child alone is not. The old saved
mount and credentials are retained if validation fails. Ordinary quota
refreshes and direct custom WebDAV reconnects still read depth-0 metadata.

The check proves only what the gateway can list at that instant, not that
every child is accessible or that the upstream service bypassed its cache.
A gateway authentication or path-access error is not evidence that a cloud
provider login expired. The separate Google Drive authorization check still
reports when a new sign-in is required.

## Managed cloud failure messages

Request and directory diagnostics identify the failed action and the numeric
HTTP status when one is available. A failed local DAV authentication or a
permission denial is not evidence of expired provider consent. A generic
server error may originate in the local gateway or the upstream driver;
Filer does not guess which. Only the existing verified Google Drive
authorization flow can determine that signing in again is required.

Managed errors at the DAV request, multistatus and download-read boundaries
do not copy raw exception messages, server-provided error hrefs, HTTP reason
phrases or response bodies into renderer messages. The error payload can
carry the original requested path, not a server-provided failed resource.
Direct custom WebDAV retains its existing diagnostics. Feedback's structured
allowlist and consent requirements are unchanged.
