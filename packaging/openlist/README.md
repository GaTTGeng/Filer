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
