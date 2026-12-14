# Windows machine update trust boundary

This branch implements offline authorization and verification only. It does not install a Windows service, publish signed metadata, change existing feeds, or silently install software.

## Roles

- A Filer release maintainer verifies the exact build and signs release metadata on a trusted machine separate from the mirror.
- The mirror receives only public metadata, its detached signature and the installer. Existing HTTPS certificate and server access keys are not signing keys. Do not put the Filer private signing key on the mirror, into the application, or in the repository.
- A future Windows broker must load its trust key from an administrator-protected provisioned location. Do not download a replacement key from the mirror or take it from the desktop client. The public key is an application trust anchor; it does not add a root certificate to Windows or mark the installer as Authenticode-signed.

## Envelope

The signing tool uses Python 3.11+ and OpenSSL. Run it against a verified local installer, using an RSA key of at least 3072 bits. Keep the private key encrypted at rest and back it up separately. Do not pass a password on the command line. The following example assumes an already approved local key and a verified release artifact:

```text
python scripts/sign-machine-update.py --installer Filer-1.3.2-win-x64-setup.exe --version 1.3.2 --sequence 1 --private-key PATH-TO-LOCAL-KEY --output signed-1.3.2
```

This creates only `machine-update.json` and `machine-update.sig` in a new local output directory. The raw RSA-PSS signature covers the exact manifest bytes, including its newline. The manifest authorizes exactly one Windows x64 installer, identified by version, channel, filename, byte count and SHA-256. It carries a strictly increasing sequence for its channel and a short validity window. Do not edit or reformat it after signing. The server cannot grant itself signing authority by returning a different key or a matching unsigned checksum.

## Before making it privileged

- Bind requests to an administrator-enabled, restricted machine installation. Do not accept commands, URLs, paths, keys, custom arguments or untrusted environment from the desktop. Use an already authenticated endpoint, restrict who can signal an update, and support disabling the broker.
- Verify trusted metadata and package identity again in the broker. Copy to an administrator-only staging location, reject junctions and reparse points, and hold the validated bytes against replacement across any handoff. Do not launch the interactive desktop as the service account.
- Store trusted channel/version and the accepted sequence in protected state, using durable and atomic writes. Fail safely on an invalid signature, stale version, rollback attempt or expiration. Protect the first installation's key and define a verified key rotation/revocation plan before deployment.
- Quiesce active transfers and existing sessions without forcing unsaved work closed. Validate the new payload in the original user context before activation; retain a recoverable previous version and test interrupted install, launch failure, restart and uninstall on Windows.
- Deploy mirror-side handling only after the publication and receiver both understand the format. Existing preview endpoints deliberately accept only the installer, portable ZIP and checksum list, and must not be given new assets prematurely.
