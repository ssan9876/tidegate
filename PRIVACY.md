# Privacy

This program will not transfer any information to other networked systems unless specifically requested by the user or
the person installing or operating it.

Tidegate has no telemetry, usage statistics or update check. Its authors receive nothing from it.

## What it does on request

- **Sync.** When an administrator starts a sync or turns on the daily sync, the server contacts Microsoft's update
  service (`sws.update.microsoft.com`). It sends a random server ID made at first use and the products and
  classifications chosen. Microsoft also sees the server's IP address. Daily sync is off until you turn it on.
- **Update downloads.** Computers that an administrator points at Tidegate are given Microsoft's download addresses and
  fetch the files from Microsoft themselves. Microsoft sees their IP addresses.

If Tidegate crashes on Windows, Windows Error Reporting may send a report to Microsoft, as for any program. That follows
the computer's own Windows settings.

[Microsoft's privacy statement](https://www.microsoft.com/privacy/privacystatement) covers data sent to Microsoft.

## What it stores

For each computer that uses it, the server keeps its client ID, name, Windows version, model, group, last contact and
update status. This stays in the server's data folder. Remove a computer on the Computers page, or delete the data folder.
