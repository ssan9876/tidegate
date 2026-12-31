# Tidegate

A self-hosted update server for Windows computers, meant to take over when WSUS is gone. It is an independent
implementation based on Microsoft's published protocol documents. It contains no Microsoft code and is not
affiliated with Microsoft.

## Status

| Area | State |
| --- | --- |
| Sync of products, classifications and update metadata from Microsoft | works |
| Search, supersedence, approve and decline, groups, daily sync | works |
| Windows desktop console, web console | works |
| **Windows computers scanning, installing and reporting** | works with Windows 11 26H2: scan, download, install (small tool, .NET and Windows cumulative updates) and status reports. Tested with one computer over HTTP; **Windows Server and HTTPS not tested yet** |
| Storing update files locally (computers download them from Microsoft), drivers, licence terms, deadlines | not built yet |
| Auto-approval, AD sign-in, WSUS import, downstream servers | not built yet |

Do not retire WSUS yet.

Tidegate gets its catalog from the same Microsoft service that WSUS uses. If Microsoft closes that service, no new
updates will arrive.

## Install

Get a package from [Releases](https://github.com/ssan9876/tidegate/releases), or run `.\build.ps1` (.NET 10 SDK) and take it from `dist\`.
The installers list what they will change and ask before doing it.

- **Windows Server:** extract the zip and run `install-windows.ps1` in an elevated PowerShell. Open *Tidegate* from the Start menu.
- **Linux with systemd:** extract the tar.gz and run `sudo sh install-linux.sh`. Open `http://127.0.0.1:8750`, through an SSH tunnel if the server has no desktop.

The first password is in `initial-password.txt` in the data folder (`C:\ProgramData\Tidegate` or `/var/lib/tidegate`).

## Uninstall

- **Windows Server:** run `uninstall-windows.ps1` from `C:\Program Files\Tidegate` in an elevated PowerShell.
- **Linux:** run `sudo sh /opt/tidegate/uninstall-linux.sh`. Add `--delete-data` to delete the data as well.

Data is otherwise kept. First point your computers elsewhere by removing the update service policy from them.

## Settings

Put overrides in `settings.json` in the data folder and restart the service. To reach the server from other computers, use HTTPS:

```json
{
  "Kestrel": { "Endpoints": { "Https": { "Url": "https://*:8750", "Certificate": { "Path": "/path/to/cert.pem", "KeyPath": "/path/to/key.pem" } } } },
  "Tidegate": { "WebConsole": true }
}
```

`WebConsole` is on by default on Linux and off on Windows. The desktop console refuses plain HTTP to another computer.

## Connect Windows computers

Client support is off until you give it an address of its own in `settings.json`. The console is never served there.

```json
{ "Tidegate": { "ClientUrl": "http://*:8530" } }
```

Open that port in the server's firewall. On a **test computer**, set the policy *Specify intranet Microsoft update service
location* to `http://server:8530` for both addresses, then check for updates. It appears under Computers.
For production use HTTPS: set `ClientUrl` to `https://*:8531` and add
`"ClientCertificate": { "Path": "...", "KeyPath": "..." }` next to it. The computers must trust that certificate.

## Layout

- `src/Tidegate.Core`: sync protocol client, metadata parser, cabinet decoder, SQLite store
- `src/Tidegate.Server`: API, web console (`wwwroot`), service host
- `src/Tidegate.Desktop`: WPF console
- `tests`: `dotnet test`

## Code signing policy

**Releases are not signed yet.** We intend to apply to SignPath Foundation. Once accepted: free code signing provided by
[SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

- Committers and reviewers: [ssan9876](https://github.com/ssan9876)
- Approvers: [ssan9876](https://github.com/ssan9876)

Changes from anyone else are reviewed by a committer before merging. Releases are built from this repository by
[GitHub Actions](.github/workflows/build.yml), and each one is approved by hand. Only files built here are signed.

Privacy: this program will not transfer any information to other networked systems unless specifically requested by the
user or the person installing or operating it. See the [privacy policy](PRIVACY.md).

## License

[MIT](LICENSE). Included components: [THIRD-PARTY.md](THIRD-PARTY.md). Report vulnerabilities as described in [SECURITY.md](SECURITY.md).
