# Office Attendance

Staff check in and out on the office's attendance machine (ZKTeco / eSSL, e.g. SenseFace 2A).
Everyone can sign in to a website from anywhere to see their attendance and reports.

```
 Attendance machine ──office network──▶  Attendance Bridge  ──https + key──▶  Attendance website
 (push / "Cloud Server")                 (Windows service on an                (public, on a host)
                                          office PC, port 8085)
```

- **Attendance.Web**: the website. It handles sign-in, the dashboard, visits, reports with Excel export, users and settings.
- **Attendance.Bridge**: a small Windows service on any office PC that is always on.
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

You need a host that runs ASP.NET Core (.NET 11), such as a Windows host with IIS, Azure App Service, or a Linux VPS. It must use **https**.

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

Pick a PC that is always on and on the same network as the machine. Give it a fixed IP address, e.g. `192.168.0.61`.

```powershell
dotnet publish Attendance.Bridge -c Release -r win-x64 --self-contained -o publish\bridge
```

1. Copy `publish\bridge` to the PC, e.g. `C:\AttendanceBridge`.
2. Edit `C:\AttendanceBridge\appsettings.json`:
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

**HTTP or HTTPS.** The bridge answers both on the same port, so the machine's HTTPS setting can be on or off. For HTTPS it uses its own certificate (`App_Data\bridge-https.pfx`, made on the first start, valid 10 years). Machines do not check certificates, so nothing else is needed.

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

- **New key**: Settings › Make a new key. Put it in the bridge's `appsettings.json`, then `Restart-Service AttendanceBridge`.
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
- For local testing, the bridge accepts `http://localhost:…` as its ServerUrl. Any other address must be https.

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
