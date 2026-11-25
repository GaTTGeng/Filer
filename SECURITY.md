# Security Policy

## Supported Versions

Security fixes are applied to the latest version on `main` and the most recent release.

## Reporting a Vulnerability

Do not open a public issue for a suspected vulnerability.

Use GitHub private vulnerability reporting for [GaTTGeng/Filer](https://github.com/GaTTGeng/Filer/security/advisories/new) when available. Otherwise, contact the repository owner privately through their GitHub profile and include:

- The affected component (`Filer.Desktop`, `Filer.Host`, or `frontend`) and version/commit.
- A minimal reproduction or proof of concept.
- The expected impact.
- Any suggested mitigation.

If the vulnerability is in the underlying NFS protocol client library, please report it to [GaTTGeng/NfsSharp](https://github.com/GaTTGeng/NfsSharp/security/advisories/new).

## Credential Safety

Never commit NFS credentials, Kerberos keytabs, cloud storage tokens, or private server addresses to the repository.
