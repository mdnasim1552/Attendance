# Office Attendance

Staff check in and out on the office's attendance machine (ZKTeco / eSSL, e.g. SenseFace 2A).
Everyone can sign in to a website from anywhere to see their attendance and reports.

```
 Attendance machine ──office network──▶  Attendance Bridge  ──https + key──▶  Attendance website
 (push / "Cloud Server")                 (Windows service on an                (public, on a host)
                                          office PC, port 8085)
```

- **Attendance.Web**: the website. It handles sign-in, the dashboard, visits, reports with Excel export, users and settings.
- **Attendance.Bridge**: a small Windows service on **one** office PC, best one that is always on (see [One bridge, on one PC](#one-bridge-on-one-pc)).
  - The machine sends its punches to it over the office network.
  - It keeps them in `App_Data\bridge.db` and sends them out to the website.
  - Nothing on the office network is opened to the internet.
  - When the internet is down, punches wait on the PC and are sent later.
  - It blocks people on the machine when the super admin asks (see [Blocking someone](#blocking-someone)).
- **Attendance.Tests**: automated tests (`dotnet test`).

## Who can do what

| | Super admin | Staff |
|---|---|---|
| Sign in | user name `superadmin` | their **name** (as on the machine) or their **ID** |
| First password | `SuperAdmin:Password` from the settings if set (e.g. in `appsettings.Local.json`); otherwise a random one written to `App_Data\FIRST-LOGIN.txt` on the website's first start | their ID, e.g. `M00012` |
| Dashboard, Visits, Report, Excel | everyone | only themselves (or everyone, if allowed in Settings) |
| People page (reset password, block sign-in, block on machine, unlock) | ✔ | |
| Settings (office name, time zone, bridge key, ask the machine) | ✔ | |

Everyone must choose their own password the first time they sign in.

**IDs come from the machine's user numbers.** Machine user 12 is `M00012`, and user 3 is `M00003`.
A number that is not all digits is used as it is (in capitals).

Other sign-in rules:
- 5 wrong passwords lock the account for 15 minutes.
- 20 wrong tries from one device block that device for 15 minutes.
- If two people have the same name, they sign in with their ID.

**Visits.** Each person's punches of a day alternate: check-in, check-out, check-in…
- A second press within 10 minutes of a check-in is ignored.
- A press within 2 minutes after a check-out is ignored.

## 1. Put the website online

You need a host that runs ASP.NET Core (.NET 11), such as a Windows host with IIS, Azure App Service, or a Linux VPS. It should use **https**: over plain http the site and the bridge still work, but passwords, the bridge key and the punches travel unprotected.

```powershell
dotnet publish Attendance.Web -c Release -o publish\web
```

1. Upload `publish\web` to the host.
2. By default the data is a SQLite file in `App_Data`. The host must let the app write to that folder.
   - To use SQL Server instead, set this in `appsettings.json`:
     ```json
     "Database": { "Provider": "SqlServer", "ConnectionString": "Server=…;Database=Attendance;…" }
     ```
3. Open the site. On the first start the super admin is made, and its password is written to `App_Data\FIRST-LOGIN.txt` on the host.
   - Sign in as `superadmin` with that password and choose your own. The file is then deleted.
   - Alternatively, set `SuperAdmin:Password` in the host's settings before the first start.
4. Go to **Settings**:
   - Set the office name and time zone.
   - Click **Make a key** and copy the key. It is shown only once.

## 2. Install the bridge on an office PC

Pick one PC on the same network as the machine, best one that is always on. Give it an IP address that never changes (a fixed IP on the PC, or a reserved address in the router), e.g. `192.168.0.61`.

**Make the program (the exe).** On the PC that has the source code, in the solution's folder:

```powershell
dotnet publish Attendance.Bridge -c Release -r win-x64 --self-contained -o publish\bridge
```

- This makes the folder `publish\bridge`, with `Attendance.Bridge.exe` in it.
- `--self-contained` puts .NET into that folder, so the office PC needs nothing installed.
- The exe needs the files next to it. Always copy the **whole folder**, not only the exe.
- `appsettings.json` in that folder is a copy of the project's file, so it holds the developer PC's values. `appsettings.Local.json` is not copied. Set the values in step 2 before starting the bridge.

**Install it.**

1. Copy `publish\bridge` to the PC, e.g. `C:\AttendanceBridge`.
2. Edit `C:\AttendanceBridge\appsettings.json`. `ServerUrl` and `ApiKey` are the website's; `MachineSerial` may stay empty:
   ```json
   "Bridge": {
     "ServerUrl": "https://attendance.myoffice.com",
     "ApiKey": "att_…the key from Settings…",
     "Port": 8085,
     "MachineSerial": ""
   }
   ```
3. In PowerShell **as administrator**, install the service and open the port to the office network only. Run these three commands one after another:
   ```powershell
   New-Service -Name "AttendanceBridge" -DisplayName "Attendance Bridge" -BinaryPathName "C:\AttendanceBridge\Attendance.Bridge.exe" -StartupType Automatic
   ```
   ```powershell
   New-NetFirewallRule -DisplayName "Attendance Bridge" -Direction Inbound -Protocol TCP -LocalPort 8085 -Action Allow -Profile Private,Domain
   ```
   ```powershell
   Start-Service AttendanceBridge
   ```
4. Open `http://localhost:8085/` on that PC. It should say **Working.**

**These steps are done once.** Windows keeps the firewall rule, and the service starts by itself every time the PC turns on (`-StartupType Automatic`), before anyone signs in. To check after a restart: `Get-Service AttendanceBridge` should show `Running`.

**"The specified service already exists".** `New-Service` was run a second time. The service is already there: go on with the next command.

**The port** must be the same number in three places: `Port` in `appsettings.json`, the firewall rule (`-LocalPort`), and the machine's Cloud Server setting. This guide uses 8085.

**Try it without installing.** Double-click `Attendance.Bridge.exe`. It runs in a window until you close it. Do not run it this way while the service is running: both would want the same port.

**Website on http or https.** `ServerUrl` may start with `https://` or `http://` (bridge 1.1.1 or later). Use `https://` whenever the website has it. With `http://` the bridge works, but the key and the punches cross the internet unprotected, and the bridge's page says so in orange.

**Machine on HTTP or HTTPS.** The bridge answers both on the same port, so the machine's HTTPS setting can be on or off. For HTTPS it uses its own certificate (`App_Data\bridge-https.pfx`, made on the first start, valid 10 years). Machines do not check certificates, so nothing else is needed.

## 3. Point the machine at the bridge

On the machine go to **Comm. › Cloud Server Setting** (on some models **ADMS**):

| Setting | Value |
|---|---|
| Server address | the bridge PC's IP, e.g. `192.168.0.61` |
| Server port | `8085` |
| HTTPS | on or off: the bridge accepts both |
| Domain name / Proxy | off |

Restart the machine. Within a minute:
- The bridge page shows the machine's serial number.
- The website's **Settings › Bridge and machine status** says *connected*.

Then, on the website's Settings:
- **Get users and names** brings everyone enrolled on the machine into **Users**.
- **Get punches** with a From/To period brings the punches the machine still has stored.

Many machines keep only a few days of punches if other software downloads and clears them.
Only one program can receive the machine's push. If the gym software or ZK software is set as the machine's Cloud Server, change that setting to the bridge.

## One bridge, on one PC

**How they talk.** The machine starts every conversation. It calls the one IP address and port in its Cloud Server setting, and nowhere else. The bridge only listens and answers: it never calls the machine and does not know the machine's IP.

- Being on the same router is not enough. The machine does not search the network for a bridge; it must be pointed at the bridge PC's IP.
- A bridge on any other PC gets nothing, and it cannot fetch the data itself.

**Install it on one PC only.** Do not install it on several PCs with the same key:

- Only the PC the machine points at receives anything.
- The website keeps one bridge status, so its status would flip between the PCs.
- An idle bridge can take an **Ask the machine** request and never carry it out.
- The saved fingerprints of a blocked person are only on the PC that did the block.

**When the bridge PC is off.** Punches are delayed, not lost:

- The machine keeps its punches in its own memory. When the machine and the bridge connect again, the bridge asks for the punches it holds, and the website ignores the ones it already has.
- If a punch is still missing, use **Settings › Get punches** for those days.
- **Block on machine**, **Unblock on machine** and **Ask the machine** wait until the PC is on.

**Moving the bridge to another PC.**

1. Unblock everyone who is blocked on the machine, or plan to copy `App_Data\bridge.db` to the new PC. That file holds their saved fingerprints.
2. On the old PC: `Stop-Service AttendanceBridge`, then `sc.exe delete AttendanceBridge`.
3. Install the bridge on the new PC as in [section 2](#2-install-the-bridge-on-an-office-pc), with the same `ServerUrl`, `ApiKey` and `Port`. Copy `App_Data\bridge.db` into its folder before starting the service, if you kept it.
4. On the machine, change the Cloud Server address to the new PC's IP. (Not needed if the new PC takes over the old PC's IP.)
5. Check the website's **Settings › Bridge and machine status**: it should say *connected* within a minute.

## Blocking someone

The **People** page has two different blocks:

| Button | What it does | When |
|---|---|---|
| **Block sign-in** | They cannot sign in to the website. The machine still takes their punches. | At once |
| **Block on machine** | The machine refuses their finger, face and card. | Within a minute |

**Block on machine** works like this, because the machine has no "blocked" switch that it obeys:

1. The bridge asks the machine for the person's user record, fingerprints and face, and keeps a copy on the office PC.
2. The bridge removes the person from the machine. The machine now refuses them.
3. **Unblock on machine** writes the person and every saved record back. They do not have to enrol again.

Good to know:
- The copies stay in `App_Data\bridge.db` on the office PC. They are never sent to the website.
- Only people being blocked are copied. The copy is deleted after the person has punched again.
- If the machine sends no fingerprint or face for someone (and they have no card or password), they are **not** removed, and People says so.
- If a step fails, People shows the reason and a **Try again** button.
- Do not delete `bridge.db` while someone is blocked: their fingerprints would be lost and they would have to enrol again.
- It needs bridge version 1.1 or later. To update the bridge: `Stop-Service AttendanceBridge`, copy the new files over the old ones (keep `appsettings.json` and `App_Data`), then `Start-Service AttendanceBridge`.

## Changing settings later

The bridge reads `appsettings.json` only when it starts. After any change to that file, run `Restart-Service AttendanceBridge` in PowerShell as administrator. Punches waiting to be sent and saved fingerprints are in `App_Data\bridge.db`, so a restart loses nothing.

- **New key**: Settings › Make a new key. Put it in the bridge's `appsettings.json`, then `Restart-Service AttendanceBridge`.
- **New website address**: change `ServerUrl` in the bridge's `appsettings.json`, then `Restart-Service AttendanceBridge`. Settings › Bridge and machine status should say *connected* again.
- **Machine serial**: `MachineSerial` empty accepts any machine. With a serial number, only that machine is accepted. Restart the service after changing it.
- **New port** (here 9000): the bridge, the firewall and the machine must all get the new number.
  1. Set `"Port": 9000` in the bridge's `appsettings.json`.
  2. Change the firewall rule, in PowerShell as administrator:
     ```powershell
     Set-NetFirewallRule -DisplayName "Attendance Bridge" -LocalPort 9000
     ```
     If it finds no rule, make one with the `New-NetFirewallRule` command from section 2 and the new port.
  3. `Restart-Service AttendanceBridge`, then open `http://localhost:9000/` on that PC. It should say **Working.**
  4. On the machine, change the port in **Comm. › Cloud Server Setting** and restart the machine.

  Until step 4 is done the machine calls the old port and nothing arrives. The punches made meanwhile stay in the machine and come through once it connects on the new port.
- **Bridge problems**: open the bridge's page at `http://localhost:8085/`. Warnings and errors also go to Windows Event Viewer › Windows Logs › Application, source *Attendance.Bridge*.
- **Remove the bridge**: `Stop-Service AttendanceBridge`, then `sc.exe delete AttendanceBridge`.

## For developers

```powershell
dotnet run --project Attendance.Web
```

```powershell
dotnet run --project Attendance.Bridge
```

```powershell
dotnet test
```

- The website runs on `http://localhost:5300` and the bridge on port 8085.
- Put this PC's own values (the bridge's `ServerUrl`/`ApiKey`/`Port`, a `SuperAdmin:Password`) in `appsettings.Local.json` next to `appsettings.json`. It overrides `appsettings.json`, and it is never committed (`.gitignore`) or published.
- The bridge accepts an `http://` or `https://` ServerUrl. `http://localhost:…` is fine for local testing; any other `http://` address works but shows the warning described in section 2.

After changing `Data/Models.cs`, add a migration:

```powershell
dotnet ef migrations add <Name> --project Attendance.Web --output-dir Data/Migrations
```

The website's API, all with header `X-Api-Key`:

| Endpoint | Body | Answer |
|---|---|---|
| `POST /api/bridge/users` | `{ "users": [{ "pin": "12", "name": "Kamrul Karim" }] }` | added, renamed |
| `POST /api/bridge/punches` | `{ "punches": [{ "pin": "12", "time": "2026-12-10T09:01:00" }] }` (machine time) | received, added, alreadyHad, newUsers, daysUpdated |
| `POST /api/bridge/status` | version, machineSerial, machineLastContact (UTC), punchesWaiting, lastError, blocks (`[{ "pin": "8", "state": "Blocked", "saved": 2, "error": null }]`) | getUsers, punchesFrom, punchesTo (the super admin's requests), blocked (the machine numbers of everyone who should be blocked now), blocksRetry (changes on "Try again") |
