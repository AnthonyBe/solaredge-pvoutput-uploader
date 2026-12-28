# SolarEdge → PVOutput Uploader

A small Windows program that runs in the background on a PC at home. It collects your solar production from your
SolarEdge inverter and uploads it to [PVOutput.org](https://pvoutput.org).

It replaces PVOutput's built-in **SolarEdge Auto Uploader**. That stopped working on 3rd November 2026, when SolarEdge
switched off its old (v1) Monitoring API and the "API key" that went with it. This program uses SolarEdge's new
**SolarEdge ONE Monitoring API (v2)** instead.

It's a single `SolarEdgeUploader.exe`, so there's nothing else to install (no .NET, no Java).

<a href="https://www.buymeacoffee.com/AnthonyBe" target="_blank"><img src="https://cdn.buymeacoffee.com/buttons/default-orange.png" alt="Buy Me A Coffee" height="28" width="119"></a>

---

## Contents

- [How it works, and why it works that way](#how-it-works-and-why-it-works-that-way)
- [Before you start: what you need](#before-you-start-what-you-need)
- [Install, step by step](#install-step-by-step)
- [Updating to a new version](#updating-to-a-new-version)
- [Uninstalling](#uninstalling)
- [Troubleshooting](#troubleshooting)
- [Support](#support)
- [Reference](#reference): settings, credit maths, commands, logs, moving the data folder, building

---

## How it works, and why it works that way

### SolarEdge now limits how often you can ask for your data

SolarEdge's new API counts every request. Each one costs one **credit**, and the **Free** plan gives you
**2,000 credits a month**. That's about 65 a day. If you run out, SolarEdge blocks your requests until next month.

The old auto uploader asked SolarEdge for data every few minutes, around the clock. Doing that on the new API would
use up a whole month's credits in about a week. So this program is careful about when and how often it asks.

### It gets more data per credit

SolarEdge stores your production in **15-minute blocks**. One request can return **up to 12 hours** of those
blocks, so asking less often doesn't lose any detail. Each time the program asks, it fetches every block since the
last time, for one credit.

### It only asks when there's something to fetch

- **Not at night.** The program works out sunrise and sunset itself from your latitude and longitude, without using
  any credits. Overnight it doesn't contact SolarEdge at all.
- **Not before the inverter wakes up.** It starts polling 15–30 minutes after sunrise, once the first 15-minute block
  of the day is complete. That first poll fetches everything from just before dawn, so nothing is missed.
- **Not after sunset, except once.** There's one final poll after sunset to collect the last block of the day.

### It spreads the month's credits evenly

Before every poll, the program works out how many credits are left this month and how many hours of daylight are
left. It then picks the poll interval that makes the credits last to the end of the month:

- in a Sydney summer (long days), every **15–16 minutes**: 16 for roughly the first half of a credit cycle, then 15
- in winter (short days), every **15 minutes**, the shortest interval SolarEdge's 15-minute data allows

It recalculates every time, so a catch-up after the PC was off just makes polls slightly less frequent for the rest
of the month.

### It keeps a safety margin

By default it only plans to use **85%** of your allowance (1,700 of 2,000). The rest is room for you to run the
`test` command or use the API yourself.

Before every poll it asks SolarEdge how many credits are left (this check is free). The answer is SolarEdge's own
count for your whole developer account, so it includes anything else using the same account, plus any extra credits
after a plan upgrade. It also says exactly when your credits renew. If SolarEdge can't answer, the program carries on
with its own count of the credits it has used. If the limit is ever reached, it stops asking until the credits renew.
It never goes beyond your plan's allocation, even if your account allows (paid) overage.

### Why the data looks the way it does on PVOutput

- **Slightly behind real time.** SolarEdge provides data in 15-minute blocks, and each block reaches PVOutput at the
  first poll after it ends. Polling starts on a block boundary (06:00, say). So on a day when the interval is 15
  minutes from the start, every poll lands just as a block finishes, and the latest point is normally no more than
  15 minutes old. When the interval is 16 minutes, or changes during the day, polls drift off the block boundaries
  for the rest of that day, and the latest point can be up to about 30 minutes old. The same happens on the rare
  occasions when SolarEdge delivers a block late: the next poll picks it up. That's the trade-off for staying within
  the Free plan.
- **5-minute points from 15-minute data.** SolarEdge only provides 15-minute blocks, but most PVOutput systems use a
  5-minute status interval. Each block is written into its three 5-minute slots: the power is the block's average,
  and the day's energy total climbs smoothly through the block.
- **Daily totals match the SolarEdge app, to the app's one decimal place.** The app shows a day's **Solar
  Production** to one decimal place (in testing it appeared to cut off the second decimal rather than round), while
  PVOutput shows the exact watt-hours. So the two rarely match exactly, but they should differ by less than 0.1 kWh.
  In testing: 24,676 Wh on PVOutput against 24.6 kWh in the app, and 21,091 Wh against 21.0 kWh. See
  [Part 12, step 6](#part-12-check-its-working) for how to compare yours.
- **Generation only, by default.** The program only sends solar *generation* (energy and power). If something else
  already sends your *consumption*, voltage, battery or temperature data to the same PVOutput system (for example a
  Tesla Powerwall uploader), that data is left alone. It can send consumption from SolarEdge meters too, if you want
  (see the [settings](#settings)).

### It recovers by itself

- **Downtime.** If the PC is off or offline, the program catches up when it's back, as far back as PVOutput accepts
  (14 days, or 90 with a PVOutput donation). The log shows its progress: see
  [Following a catch-up in the log](#following-a-catch-up-in-the-log).
- **No duplicates.** Each 5-minute point is sent once. It's only sent again if SolarEdge later corrects the value.
- **Restarts after failures.** Network problems and errors from SolarEdge or PVOutput are logged and retried. If
  something more serious goes wrong, Windows restarts the program automatically.

### When SolarEdge stops sending data

Sometimes SolarEdge has no new data to give: the inverter is switched off (for example its circuit breaker has
tripped), it has lost its connection to SolarEdge (Wi-Fi, network cable or internet down), or SolarEdge's own platform
is running late. The program can't tell these apart, but it can notice that nothing is arriving:

1. **It waits 3 hours.** SolarEdge's platform is sometimes slow, so a short gap is normal. Only daylight counts:
   no data at night is expected.
2. **It warns you.** After 3 hours of daylight with no new data, it writes a warning to its log and to the Windows
   Event Log, once a day while the problem lasts:

   > SolarEdge has had no data since 2026-12-07 14:15: check in the SolarEdge app for any errors (e.g. "Site not
   > communicating"), check your inverter and its connection to SolarEdge, and check your internet connection.

   `status` shows it too (the **Last data** line).
3. **It polls less often.** Until data comes back, it checks SolarEdge once an hour instead of every 15 minutes, so an
   outage uses about 15 credits a day instead of about 57.
4. **It fills the gap when data comes back.** It goes back to polling every 15 minutes straight away. An inverter that
   only lost its connection usually stores its readings and sends them to SolarEdge once it's back online, sometimes
   a while later. So the program fetches the missing period again about an hour after data returns and, if some is still
   missing, once more the next day. It uploads whatever has arrived. This works as far back as PVOutput accepts (14 days, or 90 with a
   donation). If the inverter was switched off, there's nothing to fill in: it produced nothing in that time.

Both the 3-hour wait and the hourly checks can be changed (`Budget.NoDataWarningHours` and
`Budget.OutagePollMinutes` in the [settings](#settings)).

### It tells you when there's a new version

SolarEdge sometimes changes its API, and this program then needs an update to keep working. So once a day (and when it
starts) it asks GitHub whether there's a newer version. If GitHub can't be reached, it tries again an hour later. If
there's a newer version:

- the log says so, once a day until you update, with a link
- the first time, there's also a warning in the Windows Event Log
- `status` shows it on its **Version** line
- if SolarEdge refuses a request or sends something unexpected, or stops sending data, that message mentions the new
  version too, because updating may be the fix.

It never downloads or installs anything by itself: you decide when to update. The check only contacts GitHub, and sends
nothing about you, your system or your solar data. To turn it off, set `"CheckForUpdates": false` in the
[settings](#settings).

Windows doesn't let a service show pop-up messages, so for an alert you'll notice, let GitHub email you
([Part 14](#part-14-recommended-get-an-email-when-theres-a-new-version)).

### Why setup includes a "developer account" and a sign-in step

The new API doesn't use a simple API key. SolarEdge requires you to:

1. create a free **developer account**,
2. register a small **application** (just a name and some settings), and
3. **approve** that application, once, using your normal SolarEdge (mySolarEdge) login. This is the same kind of
   "Sign in with…" approval you'd give any app.

After that, the program renews its access by itself every couple of hours. You'll only need to approve it again if
the PC is off for more than two weeks.

### Why it runs as a Windows service, and why setup changes some permissions

A Windows *service* starts automatically when the PC starts, even before anyone logs in, and keeps running in the
background.

The program stores your SolarEdge access (encrypted) and your PVOutput API key on the PC. So during setup, the config
file and the data folder are locked down so that only administrators and Windows itself can read them. The service has
full rights on the PC, so the program folder is locked too: anyone can read it, but only administrators can change it.

### If you pay for a higher SolarEdge plan

Set your plan in the settings and the program uses the extra credits: polling every 15 minutes around the clock,
optional consumption data, and faster catch-up after downtime.

---

## Before you start: what you need

Check every item before starting. Each one is needed.

| ✔ | What | Why |
|---|---|---|
| ☐ | A **64-bit Windows 11 PC** (or one of the other versions under [Supported Windows versions](#supported-windows-versions)) that stays on all day | The program runs on it. If the PC sleeps or is turned off, uploads pause and catch up later. |
| ☐ | An **administrator account** on that PC (one that can approve "Do you want to allow this app to make changes?" prompts) | Installing a service and locking down files needs administrator rights. |
| ☐ | Your **mySolarEdge login** (the email and password you use in the mySolarEdge app or at monitoring.solaredge.com), and you must be the **site owner** | Only the site owner can approve API access. See the note below. |
| ☐ | A **PVOutput.org account** with your solar system already set up | This is where the data goes. |
| ☐ | About **30–45 minutes** | Most of it is one-time setup on two websites. |
| ☐ | Ideally, do it **during daylight** | So you can see real data in the test steps. |

### Supported Windows versions

The program is built on Microsoft .NET 10 for 64-bit Intel/AMD (x64) Windows. What it runs on follows
[.NET 10's supported operating systems](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md):

| Windows | Supported? |
|---|---|
| **Windows 11**, 64-bit, any version Microsoft still supports | ✅ Yes. Recommended. |
| **Windows Server 2016, 2019, 2022 and 2025** (with Desktop Experience) | ✅ Yes. The automated build and tests run on Windows Server. |
| **Windows 10 Enterprise LTSC 2019 / 2021**, **IoT Enterprise LTSC** | ✅ Yes. .NET 10 supports these long-term editions. |
| **Windows 10 Home / Pro (22H2)** | ⚠️ Should work, but isn't supported. Microsoft ended support for these editions in October 2025, and .NET 10 doesn't officially support them. Problems that only happen on them may not be fixed. Upgrading to Windows 11 is recommended. |
| **Windows on Arm** (for example Snapdragon laptops) | ✅ On **Windows 11**. The same download runs through Windows' built-in x64 emulation, and every release is automatically installed and started as a service on Windows 11 on Arm before it's published. Windows 10 on Arm can't run it. |
| **32-bit Windows**, **Windows 8.1 or older** | ❌ No. |

To check your version: press **Windows key + R**, type `winver` and press **Enter**. To check it's 64-bit: open
**Settings → System → About** and look at **System type**, which should say *64-bit operating system, x64-based
processor* (or *ARM-based processor* on Windows on Arm).

> **Are you the site owner?** Sign in at [monitoring.solaredge.com](https://monitoring.solaredge.com) and look at the
> top bar. If you see only a **Sites** tab, that's normal for a homeowner. You still need to be the site's
> *owner*: if your installer set the site up under their own account, ask them to make you the owner. If your
> installer is no longer in business, SolarEdge has a site-transfer form: search for "SolarEdge transfer PV system
> ownership".
>
> **Installed the system yourself?** If you registered with SolarEdge as an *installer* to commission your own system
> (common for DIY installs), your login is an **installer account**, and it can't approve this program. SolarEdge's
> sign-in page (Part 8) will show *"We couldn't verify your account. Please try again or contact support."* You need
> a separate **homeowner** login that is the site's owner:
>
> 1. From your installer account in the monitoring portal, add a **site owner** for your site **using a different
>    email address** from your installer login. If you can't find where to do this, SolarEdge support can set it up.
> 2. Sign in once with the new login (in the mySolarEdge app or at monitoring.solaredge.com) to check that it can see
>    the site.
> 3. Use that new login in Part 8.
>
> Your developer account and application (Part 2) can stay as they are, even if you created them with your installer
> login: only the login used in Part 8 has to be the homeowner one.

---

## Install, step by step

Follow the parts in order. Don't skip any. Each step says exactly what to click or type.

> **Tip:** Where a step shows a grey code box, copy the text from the box exactly as it is, paste it where the step
> says, and press **Enter**.

### Part 1: Get your PVOutput details

You need three things from PVOutput: your **API Key**, your **System Id**, and your **Status Interval**.

1. Go to [pvoutput.org](https://pvoutput.org) and sign in.
2. Click **Settings** in the menu at the top of the page.
3. Find the **API Settings** section on the Settings page.
   1. Set **API Access** to **Enabled**.
   2. If the **API Key** box is empty, click **New Key**. A long string of letters and numbers appears.
   3. Copy the API Key and paste it into a Notepad window so you don't lose it. Keep it private.
4. On the same Settings page, find your system in the list of registered systems. Write down its **System Id** (a
   number, for example `12345`).
5. Still on the Settings page, check your **donation status**. If it says you have an active donation, write down
   **"donation: yes"**. Otherwise write **"donation: no"**.
6. Click **Save** at the bottom of the Settings page.
7. Click the **Edit** link (or button) next to your system to open the **System Editor**.
   1. Find **Status Interval** (in the live settings). Write down the value: it will be **5**, **10** or **15**
      minutes.
      - **5** or **15**: fine, leave it.
      - **10**: change it to **5**. This program only works with 5 or 15, because SolarEdge's 15-minute blocks don't
        split evenly into 10-minute slots.
   2. Find the **Automatic Uploads** section. If a **SolarEdge** device is selected there, change it to **None** (it
      no longer works and would conflict).
   3. Click **Save**.

You should now have written down: **API Key**, **System Id**, **Status Interval** (5 or 15) and **donation yes/no**.

### Part 2: Create your SolarEdge developer account and application

This is done once, on SolarEdge's developer website. You'll end up with a **Client ID** and a **Client Secret**:
think of them as the username and password for this program.

#### 2a. Sign in and create the developer account

1. Go to [developer.solaredge.com](https://developer.solaredge.com).
2. Click **Sign in**.
3. Sign in with your **mySolarEdge** email and password (the same ones you use in the mySolarEdge app).
   - If you don't have a mySolarEdge login, ask your installer to set you up as the site owner first (see
     [Before you start](#before-you-start-what-you-need)).
4. The first time you sign in, SolarEdge asks you to fill in a **developer account profile**. Enter:
   - **Company Name:** your own name, for example `Jane Smith`. Use English letters and numbers only (no accents,
     no symbols). It's just a label.
   - **Industry type:** **Other / Hobbyist**.
   - **Expected monthly API usage:** **Low - personal project**.
   - Fill in any other required fields with your own details.
5. Submit the profile. Your developer account is now on the **Free** plan (2,000 credits a month). You don't need a
   credit card.

#### 2b. Create the application

1. In the developer console, click **Create Application**.
2. **Step 1 (details).** Enter:
   - **Name:** `PVOutput Uploader` (any name is fine).
   - **Description:** `Uploads my solar production to PVOutput`.
   - **Service:** **Monitoring API**.
   - Click **Next**.

3. **Step 2 (Access Type).** Work down the page from top to bottom:
   - **Select Access Type:** choose **Site Access**. Don't choose *External Fleet Access*: it's for companies that
     manage many sites, and this program doesn't support it.
   - **Select Scopes:** tick **both** `SITE_DATA` **and** `DEVICE_DATA`. The program needs both to read your
     inverter's data.
   - **Application Logo:** leave empty.

4. Further down the same page, fill in the addresses **exactly** as below. Copy and paste them so there are no typos.

   | Field on the page | What to enter |
   |---|---|
   | **Allowed Origin URL(s)** | `http://localhost:8765` |
   | **Allowed Redirect URL(s): Label** | `PVOutput Uploader` (required, but any name is fine) |
   | **Allowed Redirect URL(s): URL** | `http://localhost:8765/callback` |
   | **Allowed Returned URL(s)** | *(leave empty)* |

   Leave **Default** selected next to the redirect URL. You don't need any of the **+ Add** links.

   > The redirect URL must be **exactly** `http://localhost:8765/callback`: `http` (not `https`), `localhost`, the
   > port `8765`, and `/callback` at the end. The program waits at this address when you approve access in Part 8.

5. Click **Submit** at the bottom of the page.
6. **Step 3 (Finished).** SolarEdge shows a **Client ID** and a **Client Secret**.
   - Click the **copy button** to the right of each one, and paste **both** into your Notepad window straight away.
   - ⚠️ **The Client Secret is only shown once.** If you lose it, you'll have to generate a new one in the console.
   - Keep the Client Secret private, like a password.
   - You don't need **Download as .env**: this program doesn't use that file. If you do download it, delete it once
     you've finished setting up, because it contains your Client Secret.
   - Check both values are in Notepad, tick **I have saved my credentials securely**, then click **Done**.

7. **(Optional) Note your credit cycle start day.** The program reads your credit cycle from SolarEdge by itself.
   This is only a fallback in case SolarEdge can't be asked. On the developer console's dashboard, the **Credit
   cycle** panel (the one showing *credits used of 2,000*) shows the dates the current cycle covers, for example
   `1 Dec – 31 Dec` or `17 Nov – 16 Dec`. Write down the **day of the month it starts on** (`1` or `17` in those
   examples).

You should now also have: **Client ID** and **Client Secret** (and, optionally, the credit cycle start day).

### Part 3: Find your location and time zone

The program uses your location to work out sunrise and sunset, so it doesn't contact SolarEdge at night.

1. Open [Google Maps](https://maps.google.com) and find your house.
2. **Right-click** on your roof. A menu appears with two numbers at the top, for example `-33.7458, 151.1412`.
3. **Click those numbers** to copy them, and paste them into your Notepad window.
   - The **first** number is your **latitude**. It's **negative** in the southern hemisphere (Australia, New
     Zealand, South Africa, South America).
   - The **second** number is your **longitude**. It's **negative** west of London (the Americas).
   - Two decimal places are enough (for example `-33.75` and `151.14`).
4. Find your **time zone name** in the "TZ identifier" column of
   [this list](https://en.wikipedia.org/wiki/List_of_tz_database_time_zones), for example:
   - Sydney, Melbourne, Canberra: `Australia/Sydney` or `Australia/Melbourne`
   - Brisbane: `Australia/Brisbane`
   - Adelaide: `Australia/Adelaide`
   - Perth: `Australia/Perth`
   - Auckland: `Pacific/Auckland`
   - London: `Europe/London`
   - New York: `America/New_York`

You should now also have: **latitude**, **longitude** and **time zone name**.

### Part 4: Download the program

1. Go to this project's [**Releases**](../../releases) page.
2. Under the newest release (the one at the top), open **Assets** and click the file named
   `SolarEdgeUploader-vX.Y.Z-win-x64.zip` (`X.Y.Z` is the version number, for example `v0.1.4`).
3. Your browser saves it to your **Downloads** folder. Don't open or unzip it yet: the next part does that.

> **Optional: check that the download is genuine.** From 0.1.8, GitHub signs a record that each zip was built from this
> project's code. If you have the [GitHub CLI](https://cli.github.com), this checks it (use your version number):
>
> ```powershell
> gh attestation verify "$HOME\Downloads\SolarEdgeUploader-vX.Y.Z-win-x64.zip" --repo AnthonyBe/solaredge-pvoutput-uploader
> ```
>
> `SHA256SUMS.txt`, also under **Assets**, only shows whether the download is complete: compare it with
> `Get-FileHash` on the zip.

### Part 5: Open PowerShell as administrator and unzip the program

All the remaining steps are done in **PowerShell**, a command window built into Windows. It has to be opened
**as administrator**.

1. Click the **Start** button (or press the **Windows** key).
2. Type `PowerShell`.
3. In the results, **right-click** **Windows PowerShell** and choose **Run as administrator**.
4. Windows asks *"Do you want to allow this app to make changes to your device?"*. Click **Yes**.
5. A blue (or black) window opens. Check that the title bar starts with **Administrator:**. If it doesn't, close
   the window and repeat from step 1.

> Keep this window open for the rest of the install. If it gets closed, open it again the same way (as
> administrator), then:
> - if you hadn't finished step 9 (unzipping) yet, start again from **step 6**, because PowerShell forgets the file
>   you picked;
> - otherwise, run **steps 10 and 11** again (allow scripts, go into the program folder), because PowerShell forgets
>   those too, then carry on where you were.

6. **Copy the zip file's location.**
   1. Open **File Explorer** (the folder icon on the taskbar, or press **Windows key + E**).
   2. Click **Downloads** on the left.
   3. Find `SolarEdgeUploader-vX.Y.Z-win-x64.zip`. If there's more than one, use the newest version number.
   4. **Right-click** it and choose **Copy as path**. (Windows 10: hold **Shift** while you right-click, or the option
      isn't shown. Windows 11: if you don't see it, click **Show more options** first.)

7. **Tell PowerShell which file to use.** Go back to the PowerShell window. Paste this line and press **Enter**:

   ```powershell
   $zip = Get-Item -LiteralPath (Read-Host 'Paste the zip file path').Trim('"')
   ```

   PowerShell asks *Paste the zip file path:*. Right-click in the window to paste the location you copied in step 6,
   then press **Enter**. Nothing else is printed if it worked. If you see red text saying the path doesn't exist,
   repeat step 6 and this step.

   > The program is installed from exactly the file you pick here, so pick the one **you** downloaded from this
   > project's Releases page.

8. **Check it's the right file.** Paste and press **Enter**:

   ```powershell
   $zip.FullName
   ```

   It prints the file's location. Check that it's the file in **your** Downloads folder, with the version you
   downloaded. If it isn't, repeat steps 6 and 7.

9. **Unblock the file and unzip it into the program folder.** Windows marks downloaded files as "from the internet",
   which stops the setup script from running, so unblock it first. Paste these lines and press **Enter**:

   ```powershell
   Unblock-File -LiteralPath $zip.FullName
   Expand-Archive -LiteralPath $zip.FullName -DestinationPath 'C:\Program Files\SolarEdgeUploader' -Force
   ```

   Nothing is printed if it worked.

10. **Allow the setup script to run in this window.** Windows blocks PowerShell scripts by default. This line allows
   them **only in this PowerShell window, until you close it**, and changes nothing else on your PC. Paste and press
   **Enter**:

   ```powershell
   Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force
   ```

11. **Go into the program folder.** Paste and press **Enter**:

   ```powershell
   cd 'C:\Program Files\SolarEdgeUploader'
   ```

   The prompt now ends with `C:\Program Files\SolarEdgeUploader>`.

12. **Check the files are there.** Paste and press **Enter**:

    ```powershell
    Get-ChildItem
    ```

    The list should include `SolarEdgeUploader.exe`, `uploader.sample.json`, `install-service.ps1` and
    `uninstall-service.ps1`.

#### Using a different folder

The program doesn't have to be in `C:\Program Files`. If you keep your programs somewhere else, for example
`D:\Application`, use a folder such as `D:\Application\SolarEdgeUploader` wherever this guide says
`C:\Program Files\SolarEdgeUploader`. Three things to know:

- **Give it a folder of its own**, on a drive in this PC that uses NTFS (almost every Windows drive does; many USB
  sticks don't). The setup script (Part 11) locks that folder so that only
  administrators can change it, because the service runs with full rights on the PC. It doesn't change the folder above it
  or your other programs, and it stops if it finds other things in the program's folder.
- The script may warn that other accounts could rename or replace things in the folder **above** it, or above your settings
  or data if you moved those. That's normal for a folder you made yourself, and only matters if you share the PC or are
  worried about malware. `C:\Program Files` doesn't have that gap.
- Until Part 11, other accounts on the PC can change the files in your folder. If you share the PC, lock it yourself
  straight after unzipping (step 9), with your own folder in the first line:

  ```powershell
  $folder = 'D:\Application\SolarEdgeUploader'
  icacls $folder /setowner "*S-1-5-32-544" /T
  icacls $folder /reset /T
  icacls $folder /inheritance:r /grant:r "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-545:(OI)(CI)RX"
  ```

### Part 6: Create your settings file (`uploader.json`)

The program reads its settings from a file called `uploader.json`. You'll make it from the sample file.

1. **Copy the sample.** Paste and press **Enter**:

   ```powershell
   Copy-Item .\uploader.sample.json .\uploader.json
   ```

2. **Lock the file before you put your passwords in it.** This lets only administrators and Windows read it (Part 11
   locks it again, along with everything else). Paste and press **Enter**:

   ```powershell
   icacls .\uploader.json /inheritance:r /grant:r "*S-1-5-32-544:F" "*S-1-5-18:F"
   ```

   You should see `Successfully processed 1 files; Failed processing 0 files`.

3. **Open it in Notepad.** Paste and press **Enter**:

   ```powershell
   notepad .\uploader.json
   ```

   > Open it this way, from the administrator PowerShell window. If you open it from File Explorer instead, Notepad
   > won't be allowed to save it in `C:\Program Files`.

4. Notepad shows this:

   ```json
   {
     "SolarEdge": {
       "ClientId": "YOUR-SITE-ACCESS-APP-CLIENT-ID",
       "ClientSecret": "YOUR-SITE-ACCESS-APP-CLIENT-SECRET",
       "RedirectUri": "http://localhost:8765/callback",
       "InverterSerials": [],
       "UploadConsumption": false,
       "UploadVoltage": false
     },
     "PvOutput": {
       "ApiKey": "YOUR-PVOUTPUT-API-KEY",
       "SystemId": 12345,
       "StatusIntervalMinutes": 5,
       "DonationMode": false,
       "MaxRequestsPerHour": 20,
       "DryRun": false
     },
     "Budget": {
       "Tier": "Free",
       "BillingCycleDay": 1,
       "BudgetFraction": 0.85,
       "MinPollMinutes": 15,
       "MaxPollMinutes": 120,
       "CountTokenRefreshes": false,
       "InitialBackfillDays": 0
     },
     "Location": {
       "Latitude": -33.87,
       "Longitude": 151.21,
       "DaylightPaddingMinutes": 30
     },
     "TimeZone": "Australia/Sydney",
     "DataDirectory": "C:\\ProgramData\\SolarEdgeUploader"
   }
   ```

5. **Change only these values.** Replace what's between the quotes, or the number, and nothing else:

   | Line | Replace with | Example |
   |---|---|---|
   | `"ClientId": "…"` | your SolarEdge **Client ID** (Part 2), inside the quotes | `"ClientId": "a1b2c3d4…"` |
   | `"ClientSecret": "…"` | your SolarEdge **Client Secret** (Part 2), inside the quotes | `"ClientSecret": "Xy7…"` |
   | `"ApiKey": "…"` | your PVOutput **API Key** (Part 1), inside the quotes | `"ApiKey": "0123abcd…"` |
   | `"SystemId": 12345` | your PVOutput **System Id**, a number **without** quotes | `"SystemId": 54321` |
   | `"StatusIntervalMinutes": 5` | your PVOutput **Status Interval**: `5` or `15`, without quotes | `"StatusIntervalMinutes": 5` |
   | `"DonationMode": false` | `true` if you have an active PVOutput donation, otherwise leave `false` (lowercase, no quotes) | `"DonationMode": true` |
   | `"Latitude": -33.87` | your **latitude** (Part 3), a number without quotes, keep the minus sign if it has one | `"Latitude": -33.75` |
   | `"Longitude": 151.21` | your **longitude** (Part 3), a number without quotes | `"Longitude": 151.14` |
   | `"TimeZone": "Australia/Sydney"` | your **time zone name** (Part 3), inside the quotes | `"TimeZone": "Australia/Brisbane"` |
   | `"BillingCycleDay": 1` | optional: your **credit cycle start day** (Part 2, step 7), a number without quotes. Only used if SolarEdge can't be asked | `"BillingCycleDay": 17` |

   Leave everything else exactly as it is, with one exception:

   > **Installing in the evening?** If you'll first start the program (in Part 10 or Part 11) more than about two
   > hours after sunset, also change `"InitialBackfillDays": 0` to `"InitialBackfillDays": 1`. Otherwise today is too
   > late for today's last poll and the program starts from tomorrow, so today's production never reaches PVOutput.
   > The value counts back from the day of the program's first **successful** poll (normally tomorrow morning). If
   > the PC will be off tomorrow, use the number of days from today to that poll instead. It can't reach further back
   > than PVOutput accepts: at most `13` (`89` with a PVOutput donation).
   >
   > It only takes effect if it's set before that first poll. If you've already started the program tonight and the
   > log says it's waiting for daylight, you can still change it: save `uploader.json` (**Ctrl+S**) first, then
   > restart the program. In the Part 10 dry run, press **Ctrl+C** and run `.\SolarEdgeUploader.exe` again. Once
   > it's installed as a service (Part 11), run `Restart-Service SolarEdgeUploader`. After the first poll, changing
   > it does nothing.

   **Rules for this file. Breaking one stops the program starting:**
   - Keep every `"` quote, `:` colon, `,` comma, `{` and `}` exactly where they are.
   - Text values go **inside quotes**. Numbers, `true` and `false` have **no** quotes.
   - `true` and `false` are lowercase.
   - Don't add a comma after the last item in a `{ … }` block.
   - In the `DataDirectory` path, every backslash is doubled (`\\`). Leave that line alone.

6. Save the file: in Notepad press **Ctrl+S**, then close Notepad.

### Part 7: Check your settings

1. In PowerShell, paste and press **Enter**:

   ```powershell
   .\SolarEdgeUploader.exe validate
   ```

2. You should see:

   ```
   C:\Program Files\SolarEdgeUploader\uploader.json is valid.
   ```

3. If you see **Configuration errors** instead, each line says what's wrong. Run `notepad .\uploader.json`, fix it,
   save, and run `validate` again until it says **is valid**. A message mentioning *"JSON"* or *"line"* usually
   means a missing quote, comma or brace (see the rules in Part 6).

### Part 8: Approve access to your SolarEdge site (`authorize`)

This is the one-time approval explained in [Why setup includes a "developer account"](#why-setup-includes-a-developer-account-and-a-sign-in-step).

> **This step often doesn't finish by itself. That's expected, and there's a manual way to finish it**
> (see [If step 6 didn't happen](#if-step-6-didnt-happen) below, which takes about a minute).
>
> **Why it happens:** after you click **Approve**, SolarEdge sends your browser back to this program with a one-time
> code. Normal sign-in systems also send back a random "state" value that the program created, so the program can
> check the code really belongs to the sign-in it started. SolarEdge's sign-in has a bug: it **doesn't send the state
> back**. Version 0.1.2 and later accept a code without one, but the hand-over between the browser and the program can
> still fail: for example, if the browser shows *"This site can't be reached"*, if you approved on a different device
> (a phone or another PC), or if something else on the PC is using port 8765. In those cases the code is still in
> the browser's address bar, and you can give it to the program yourself.

1. In PowerShell, paste and press **Enter**:

   ```powershell
   .\SolarEdgeUploader.exe authorize
   ```

2. PowerShell prints a long web address, and your web browser opens it automatically. The console says it is
   *waiting* for SolarEdge.
   - If no browser opens, copy the whole address PowerShell printed (it starts with
     `https://connect.solaredge.com/authorize?`) and paste it into your browser.
3. In the browser, sign in with the site owner's **homeowner** mySolarEdge login: the email and password you use to
   see your system in the mySolarEdge app. Don't use an installer login (see
   [Installed the system yourself?](#before-you-start-what-you-need) if you set the system up yourself).
4. If you own more than one site, choose the one to connect.
5. SolarEdge shows a consent screen naming your application (for example "PVOutput Uploader"). Click **Approve**.
6. The browser shows a short page saying **Done. You can close this tab and go back to the console.** Close the tab.
7. Back in PowerShell you should see:

   ```
   Authorised for SolarEdge site 1234567. Tokens saved (encrypted) to C:\ProgramData\SolarEdgeUploader\tokens.dat.
   Next: run 'SolarEdgeUploader.exe test', then install the service.
   ```

#### If step 6 didn't happen

For example, the browser says *"This site can't be reached"* or shows an error, or PowerShell says it timed out or
is still waiting. Do this instead:

1. Look at the browser's **address bar**. It looks like
   `http://localhost:8765/callback?code=AbC123…&site_id=1234567`.
2. Note the value after `code=` (up to the `&`) and the number after `site_id=`.
3. In PowerShell, press **Ctrl+C** to stop the waiting command, then run this (replace the two values), **within a
   minute or two**, because the code expires quickly and only works once:

   ```powershell
   .\SolarEdgeUploader.exe authorize --code PASTE-THE-CODE-HERE --site 1234567
   ```

4. You should see `Authorised for SolarEdge site …` as in step 7. If it says the code wasn't accepted, start Part 8
   again from step 1.

### Part 9: Test the connections

1. Paste and press **Enter**:

   ```powershell
   .\SolarEdgeUploader.exe test
   ```

   This checks PVOutput, then reads the last 2 hours from SolarEdge (**1 credit**). It **doesn't upload anything**.

2. You should see something like this (during daylight):

   ```
   PVOutput OK: system 'My House' (6930 W), 5-minute status interval.
   Reading SolarEdge inverter telemetry for the last 2 hours (uses 1 credit)...
   SolarEdge OK: 9 15-minute values.
     2026-12-03 14:30       728 Wh      3330 W   227.1 V
     2026-12-03 14:45       764 Wh      2740 W   235.6 V
     ...
   These would become PVOutput statuses like (energy here is only from the last 2 hours):
     20261203,16:15,3339,723
     ...
   SolarEdge credits OK: 312 of 2,000 used, 1,688 left (plan FREE); credits renew 2027-01-01 11:00; on track to last the cycle.
   ```

   - The times should be in **your local time**.
   - At night, the SolarEdge part shows few or no values. That's normal.

3. If a line says **FAILED**, see [Troubleshooting](#troubleshooting).

### Part 10 (recommended): Try a "dry run"

A dry run does everything except actually send the data, so you can see what *would* be uploaded. Do it during
daylight.

1. Open the settings: `notepad .\uploader.json`
2. Change `"DryRun": false` to `"DryRun": true`. Save (**Ctrl+S**) and close Notepad.
3. Run the program in the window (not as a service yet):

   ```powershell
   .\SolarEdgeUploader.exe
   ```

4. Within a few seconds you should see lines like:

   ```
   info: ...UploaderWorker[0] SolarEdge → PVOutput uploader 0.1.4 started. Site 1234567. Tier Free: ... (DRY RUN).
   info: SolarEdge[0] SolarEdge inverters/telemetry ... (credits used this cycle: 2)
   info: ...UploaderWorker[0] Poll done: 1 SolarEdge calls, 40 15-minute values
   info: PVOutput[0] DRY RUN >>> 20261204,06:05,2,30;20261204,06:10,3,30;...
   info: ...UploaderWorker[0] Next SolarEdge poll 2026-12-04 10:47 (every 15 min (1697 credits left this cycle))
   ```

   - The `DRY RUN >>>` lines list what would be sent: `date,time,energy so far today (Wh),power (W)`. The energy
     should climb through the day.
   - At night it just says `Next SolarEdge poll … (waiting for daylight)`. That's normal.
5. Press **Ctrl+C** to stop it.
6. Open the settings again (`notepad .\uploader.json`), change `"DryRun": true` back to `"DryRun": false`, save and
   close.

### Part 11: Install it as a Windows service

1. Make sure `"DryRun"` is `false` in `uploader.json` (Part 10, step 6).
2. Paste and press **Enter**:

   ```powershell
   .\install-service.ps1
   ```

3. The script:
   - checks your settings,
   - locks the program folder so only administrators can change it,
   - locks `uploader.json` and the data folder (`C:\ProgramData\SolarEdgeUploader`) so only administrators and
     Windows can read them,
   - checks that Part 8 (`authorize`) was done,
   - installs the **SolarEdgeUploader** service (starts automatically with Windows, and restarts itself if it ever
     fails),
   - starts it.
4. It finishes by showing a small table. **Status** should say **Running**:

   ```
   Name              Status  StartType
   ----              ------  ---------
   SolarEdgeUploader Running Automatic
   ```

   If you see red error text instead, see [Troubleshooting](#troubleshooting).

The service uploads everything since sunrise straight away, then keeps going by itself. You can close PowerShell.

### Part 12: Check it's working

Wait about 20 minutes (during daylight), then check:

1. **Is the service running?** In an administrator PowerShell, paste and press **Enter**:

   ```powershell
   Get-Service SolarEdgeUploader
   ```

   **Status** should be **Running**.

2. **What is it doing?** Paste and press **Enter**:

   ```powershell
   cd 'C:\Program Files\SolarEdgeUploader'; .\SolarEdgeUploader.exe status
   ```

   This shows SolarEdge's credit balance (used, left and when they renew), the last and next poll, today's polling
   times, and when SolarEdge last had data
   (**Last data**). If that line says **NO DATA FROM SOLAREDGE**, see
   [When SolarEdge stops sending data](#when-solaredge-stops-sending-data).

3. **The log.** Paste and press **Enter** (shows the last 20 lines of today's log):

   ```powershell
   Get-Content "C:\ProgramData\SolarEdgeUploader\logs\uploader-$(Get-Date -Format yyyy-MM-dd).log" -Tail 20
   ```

   Look for `>>>` lines (data sent) followed by `<<< Success` lines (PVOutput accepted it). `WARN` or `ERROR` lines
   mean something needs attention.

   > If you try to open `C:\ProgramData\SolarEdgeUploader` in File Explorer, Windows may offer a **Continue** button
   > to give your account access. Don't click it, because that weakens the protection set up in Part 11. Use the
   > PowerShell command above instead.

4. **PVOutput.** Open your system's live (daily) graph on PVOutput. Today's generation should be there, up to
   15 minutes ago, or up to about 30 at times (see
   [Why the data looks the way it does](#why-the-data-looks-the-way-it-does-on-pvoutput)).

5. **SolarEdge credits.** In [developer.solaredge.com](https://developer.solaredge.com), the **Credit cycle** gauge
   should go up by about 4 an hour during the day and stay well under 2,000 for the month.

6. **The next day, compare yesterday's total with the SolarEdge app.** This is the best check that nothing is being
   missed or counted twice. Do it for the first few days, and any time something looks off.
   1. In the **mySolarEdge** app (or at [monitoring.solaredge.com](https://monitoring.solaredge.com)), look at
      **yesterday's Solar Production**, for example `21.0 kWh`.
   2. On PVOutput, open your system and look at **yesterday's generation**, for example `21.091kWh`. It's in the list
      of daily outputs, or at the end of yesterday's live graph.
   3. They should agree to within **0.1 kWh**. The app only shows one decimal place, so a small difference is normal:
      21,091 Wh on PVOutput and 21.0 kWh in the app is a match.
   4. A bigger difference is only expected while a catch-up is still running: after the PC was off, or on the day you
      installed. The program fetches each whole day, from before sunrise, even if it started later. A short gap is
      filled at the next poll. After a long outage, catching up can take several polls, because each poll makes at
      most a few requests to stay within the credit limits. `status` shows how far it has got (*Generation up to* and
      *Catching up*), and so does the log (see [Following a catch-up in the log](#following-a-catch-up-in-the-log)).
      Catch-up only goes back as far as PVOutput accepts: the last 14 days *including today* (so 13 days before
      today), or 90 with a donation. Days older than that stay missing. Otherwise, if a day is still out by more than about 0.2 kWh once it's caught up, see
      [Support](#support).
   5. **Installed in the evening?** If the first start was more than about two hours after sunset and you didn't set
      `InitialBackfillDays` (see Part 6), the program's first poll is the next morning, and it starts from that day.
      The install day never reaches PVOutput and won't match, and neither will any days the PC was off before that
      first poll. They can't be added afterwards. Days from the first poll onwards will match.
   6. If you set `SolarEdge.InverterSerials` to upload only some of your inverters, PVOutput only gets their
      production, while the app shows the whole site. Then the totals won't match, and that's expected.

### Part 13: Keep the PC awake

The program can only run while the PC is on and awake.

1. Open **Settings → System → Power** (Windows 11: **Power & battery**).
2. Under **Screen and sleep** (Windows 11: **Screen, sleep & hibernate timeouts**), set **"When plugged in, put my
   device to sleep after"** to **Never**. Turning the *screen* off is fine.

If the PC does sleep or restart, the program catches up when it's back.

### Part 14 (recommended): Get an email when there's a new version

The program notes new versions in its log, but you might not look there often. GitHub can email you instead:

1. Sign in to [GitHub](https://github.com), or create a free account.
2. Open [this project's page](https://github.com/AnthonyBe/solaredge-pvoutput-uploader).
3. At the top right, click **Watch**, then **Custom**.
4. Tick **Releases** (only that one), and click **Apply**.

**You're done.**

---

## Updating to a new version

Your settings (`uploader.json`) and your SolarEdge approval are kept. You don't need to repeat Parts 1–3, 6 or 8,
or Part 11 if the program is in `C:\Program Files`.
To check whether there's a newer version, run `.\SolarEdgeUploader.exe status` and look at the **Version** line, or compare
it with [Releases](../../releases).

> **Is the program somewhere other than `C:\Program Files`?** Whichever way you update, finish by running the setup script
> again. It locks the new files, keeps your settings, and restarts the service. In PowerShell opened **as
> administrator** (Part 5, steps 1–5), with your own folder in the second line:
>
> ```powershell
> Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force
> cd 'D:\Application\SolarEdgeUploader'
> .\install-service.ps1
> ```
>
> (Add `-ConfigPath <file>` if you used it when installing. If you set `SOLAREDGE_UPLOADER_CONFIG` or
> another `SOLAREDGE_UPLOADER_…` variable just for that window, set it again in this window first.)

There are two ways to update: the **easy way** uses only windows and mouse clicks; the
[PowerShell way](#updating-with-powershell) does the same with commands.

### The easy way

**1. Download the new version.** Download the new `SolarEdgeUploader-vX.Y.Z-win-x64.zip` from
[Releases](../../releases) (Part 4).

**2. Unblock the download.**
1. Open **File Explorer** (**Windows key + E**) and click **Downloads**.
2. **Right-click** the new zip and choose **Properties**.
3. At the bottom of the **General** tab, if there's a **Security** line saying *"This file came from another
   computer…"*, tick **Unblock**. (If there's no such line, skip this.)
4. Click **OK**.

**3. Stop the service.**
1. Press **Windows key + R**, type `services.msc` and press **Enter**. The **Services** window opens. (If Windows asks
   for permission, click **Yes**.)
2. Scroll down the list (it's in alphabetical order) to **SolarEdgeUploader** and click it once.
3. Click **Stop** on the left (or right-click it and choose **Stop**).
4. Wait until its **Status** column is empty (no longer *Running*). Leave the Services window open.

**4. (Optional) Back up the current program.**
1. In File Explorer, click in the address bar at the top, type `C:\Program Files\SolarEdgeUploader` and press
   **Enter**.
2. If there's already a backup copy from an earlier update (`SolarEdgeUploader - Copy`), delete it first (right-click →
   **Delete**, then **Continue** if asked), so the backup is always the version you're replacing now.
3. **Right-click** `SolarEdgeUploader` (the one whose **Type** is *Application*; it's `SolarEdgeUploader.exe` if File
   Explorer shows file extensions) and choose **Copy** (Windows 11: the copy icon at the top of the menu).
4. Right-click an empty part of the folder and choose **Paste**. If Windows says you need administrator permission,
   click **Continue**.
5. A new file named `SolarEdgeUploader - Copy` appears (`SolarEdgeUploader - Copy.exe` if File Explorer shows file
   extensions; on Windows in another language, the word "Copy" is in that language). That's your backup, called
   "the backup copy" below.

**5. Unpack the new version over the old one.**
1. Go back to **Downloads** in File Explorer.
2. **Right-click** the new zip and choose **Extract All…**.
3. In the box that opens, replace the folder shown with exactly `C:\Program Files\SolarEdgeUploader` (you can
   click **Browse…** and pick it instead).
4. Untick **Show extracted files when complete** if you like, then click **Extract**.
5. If Windows says you need administrator permission, click **Continue**.
6. When it asks about files that already exist, choose **Replace the files in the destination**.

The zip doesn't contain `uploader.json`, so your settings are never overwritten.

**6. Start the service.**
1. Go back to the **Services** window and click **SolarEdgeUploader**.
2. Click **Start** on the left.
3. Its **Status** should change to **Running**.

**7. Check the new version is running.** Open the newest log file in
`C:\ProgramData\SolarEdgeUploader\logs` using the command in [Part 12, step 3](#part-12-check-its-working)
(from an administrator PowerShell). The newest `started` line shows the version number.

**If the new version won't start:** stop the service (step 3), then:

- **If you made the backup in step 4:** in `C:\Program Files\SolarEdgeUploader`, delete `SolarEdgeUploader` (the one
  whose **Type** is *Application*) and rename the backup copy (`SolarEdgeUploader - Copy`) to `SolarEdgeUploader` (if File Explorer shows
  `.exe` on the end of the names, keep the `.exe`).
- **If you skipped the backup:** don't delete anything. Download the zip of the version you had before from
  [Releases](../../releases) (each release has its own zip) and unpack it over the program folder exactly as in steps
  2 and 5.

Start the service again (step 6), then report it (see [Support](#support)).

### Updating with PowerShell

1. Download the new `SolarEdgeUploader-vX.Y.Z-win-x64.zip` from [Releases](../../releases) (Part 4).
2. Open **PowerShell as administrator** (Part 5, steps 1–5).
3. Pick the new zip file the same way as in Part 5, steps 6–8 (**Copy as path**, the `$zip = …` line, and checking
   `$zip.FullName` shows the new version in **your** Downloads folder).
4. Paste these lines one at a time, pressing **Enter** after each. If any line shows red error text, stop and go to
   **If the update fails** below.

   ```powershell
   Stop-Service SolarEdgeUploader
   Copy-Item -LiteralPath 'C:\Program Files\SolarEdgeUploader\SolarEdgeUploader.exe' -Destination 'C:\Program Files\SolarEdgeUploader\SolarEdgeUploader.exe.previous' -Force
   Unblock-File -LiteralPath $zip.FullName
   Expand-Archive -LiteralPath $zip.FullName -DestinationPath 'C:\Program Files\SolarEdgeUploader' -Force
   Start-Service SolarEdgeUploader
   ```

   The second line keeps a copy of the old program as `SolarEdgeUploader.exe.previous`, in case you need to go back.
   The zip doesn't contain `uploader.json`, so your settings are never overwritten.

5. Check the new version is running:

   ```powershell
   Get-Content "C:\ProgramData\SolarEdgeUploader\logs\uploader-$(Get-Date -Format yyyy-MM-dd).log" -Tail 5
   ```

   The newest `started` line should show the new version number.

Read the release notes (or `CHANGELOG.md`) for anything you need to change in `uploader.json`. Usually there's
nothing.

**If the update fails** (red text in step 4, or the service won't start), put the old program back. Paste these one
at a time:

```powershell
Stop-Service SolarEdgeUploader -ErrorAction SilentlyContinue
Copy-Item -LiteralPath 'C:\Program Files\SolarEdgeUploader\SolarEdgeUploader.exe.previous' -Destination 'C:\Program Files\SolarEdgeUploader\SolarEdgeUploader.exe' -Force
Start-Service SolarEdgeUploader
Get-Service SolarEdgeUploader
```

**Status** should say **Running** again. Then report it, with the error text (see [Support](#support)).

---

## Uninstalling

1. Open **PowerShell as administrator** (Part 5, steps 1–5), then paste these one at a time:

   ```powershell
   Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force
   cd 'C:\Program Files\SolarEdgeUploader'
   .\uninstall-service.ps1
   ```

   This stops and removes the service. It leaves your files.

2. To remove everything, also run:

   ```powershell
   cd $HOME
   Remove-Item 'C:\Program Files\SolarEdgeUploader' -Recurse -Force
   Remove-Item 'C:\ProgramData\SolarEdgeUploader' -Recurse -Force
   ```

3. Optionally, delete the application in [developer.solaredge.com](https://developer.solaredge.com). That also
   cancels the access you approved in Part 8.

---

## Troubleshooting

| What you see | What it means / what to do |
|---|---|
| `…cannot be loaded because running scripts is disabled on this system` | Run `Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force` in the same window (Part 5, step 10), then try again. |
| `…is not digitally signed` or `…cannot be loaded. The file … is not digitally signed` | The files are still marked as downloaded. Run `Get-ChildItem 'C:\Program Files\SolarEdgeUploader' \| Unblock-File`, then try again. |
| `The term '.\SolarEdgeUploader.exe' is not recognized` | PowerShell isn't in the program folder. Run `cd 'C:\Program Files\SolarEdgeUploader'` first. |
| Notepad says *Access is denied* or *You don't have permission* when saving | Notepad wasn't opened from an **administrator** PowerShell. Close it and run `notepad .\uploader.json` from the administrator window. |
| `validate` shows *Configuration errors* | Each line explains the problem. A *JSON* error means a missing or extra quote, comma or brace: compare carefully with the sample in Part 6. |
| `validate`: *"PvOutput.StatusIntervalMinutes must be 5 or 15"* | Set your PVOutput Status Interval to 5 (Part 1, step 7), and `StatusIntervalMinutes` to the same value. |
| *"DataDirectory can't be …"* or *"DataDirectory … already holds other files or folders"* | The data folder gets locked, so it has to be a folder of its own. Use `C:\\ProgramData\\SolarEdgeUploader`, or a new, empty folder. |
| `install-service.ps1`: *"… also holds things that aren't part of this program"* | The setup script locks the program folder, so it has to be the program's own. Move the program into its own folder (see [Using a different folder](#using-a-different-folder)), or move the other things out. |
| `install-service.ps1`: *"Other accounts on this PC may be able to rename or replace …"* | Only a warning. See [Using a different folder](#using-a-different-folder). |
| `authorize`: *"Couldn't restrict … to Administrators and SYSTEM"* | PowerShell isn't running as administrator. Close it and reopen it **as administrator** (Part 5). |
| `authorize`: the browser shows *"This site can't be reached"* or an error at `localhost:8765` after approving | Common and expected (see the note in Part 8). Follow [If step 6 didn't happen](#if-step-6-didnt-happen). |
| `authorize`: *"SolarEdge didn't accept the code"* | The code expired or was already used. Run `authorize` again and be quicker with the manual step. |
| `authorize`: SolarEdge's page says *"We couldn't verify your account. Please try again or contact support."* | You signed in with an **installer** login (common if you installed the system yourself). Site Access needs the site owner's **homeowner** login, the one you use in the mySolarEdge app. See *Installed the system yourself?* in [Before you start](#before-you-start-what-you-need). Recreating the application, clearing cookies or trying another browser won't help. |
| SolarEdge sign-in says your login can't approve, or you can't see your site | You're not the site **owner**. See the note in [Before you start](#before-you-start-what-you-need). |
| SolarEdge page shows a *redirect_uri* / *redirect URI mismatch* error | The **Allowed Redirect URL** in your SolarEdge application and the redirect URI in `uploader.json` must both be exactly `http://localhost:8765/callback`. |
| `test`: `PVOutput FAILED: … 401` | The PVOutput **API Key** or **System Id** in `uploader.json` is wrong, or API Access isn't enabled (Part 1). |
| `test`: *"PVOutput's status interval is X min but PvOutput.StatusIntervalMinutes is Y"* | Make them the same (5 or 15). |
| `test`: `SolarEdge FAILED: … 401` or *"Run 'SolarEdgeUploader.exe authorize'"* | Do Part 8 again. |
| `test`: `SolarEdge FAILED: … 403` | The application doesn't have both scopes (**SITE_DATA** and **DEVICE_DATA**), or it's *Fleet* instead of *Site Access*, or you're not the site owner. Fix the application (Part 2) and run `authorize` again. |
| `install-service.ps1`: *"No SolarEdge authorisation yet"* | Do Part 8 first. |
| Service shows **Stopped** shortly after starting | Look at the log (Part 12, step 3). *"No SolarEdge authorisation found"*: do Part 8, then `Start-Service SolarEdgeUploader`. |
| Log or Event Log: *"SolarEdge has had no data since …"*, or `status` says **NO DATA FROM SOLAREDGE** | SolarEdge isn't getting anything from your inverter. Check the mySolarEdge app for errors such as "Site not communicating", check the inverter (is it on? has its circuit breaker tripped?) and its network connection, and your internet. The program fills in the gap by itself once data is back. See [When SolarEdge stops sending data](#when-solaredge-stops-sending-data). |
| Nothing new on PVOutput at night | Normal: no sun, no polls. The first poll is 15–30 minutes after sunrise. |
| PVOutput's daily total is a little different from the SolarEdge app (for example 21,091 Wh vs 21.0 kWh) | Normal: the app shows one decimal place. Within 0.1 kWh is a match (see Part 12, step 6). |
| PVOutput is 15–30 minutes behind the SolarEdge app | Normal: SolarEdge provides data in 15-minute blocks, and each block is uploaded at the first poll after it ends. It's at most 15 minutes when polls land on block boundaries. |
| Log: *"monthly credit limit reached"* | Something else is also using your SolarEdge credits (`status` shows SolarEdge's own count for the whole account), or the plan changed. Polling resumes when the credit cycle resets. Lower `BudgetFraction` if you use the API for other things. |

Still stuck? See [Support](#support).

---

## Support

### Where to ask

All support goes through this repository's **[Issues](../../issues/new/choose)**: problems, questions and
suggestions. Please don't use email, social media or PVOutput's forums for it, so that answers stay in one place where
the next person can find them.

1. **Search first.** Someone may already have reported the same thing:
   [existing issues](../../issues?q=is%3Aissue), including closed ones.
2. **Use the bug report form** for anything that isn't working. It asks for what's needed to look into it.
3. **One problem per issue.**

### What to expect

This is a free tool, written and maintained in spare time. It comes with no warranty (see the [licence](LICENSE)),
and there's no guaranteed response time.

- **Setup and install:** only limited help, if any, can be given. The [install guide](#install-step-by-step) is
  written to be followed step by step without help, and the [Troubleshooting](#troubleshooting) table covers the
  common problems. Please work through both first. If a step in the guide is wrong, unclear or missing something,
  that *is* worth reporting: fixing the guide helps everyone.
- **Bugs in how it runs** (data missing or wrong on PVOutput, credits used faster than expected, the service stopping)
  are the most useful reports. They get looked at as time allows.
- **Not covered:** your PC, network or Windows setup; your SolarEdge or PVOutput account (sign-in, site ownership,
  API access); outages or changes on SolarEdge's or PVOutput's side. For those, contact the installer, SolarEdge or
  PVOutput. This project isn't affiliated with either company.

### Reporting a problem with how it runs: include the log

For anything that goes wrong once it's running, **attach the log file for the day of the problem**. Include the day
before too if the problem started early in the morning or overnight. Without the log, it's usually impossible to tell
what happened.

The logs are in `C:\ProgramData\SolarEdgeUploader\logs`, one file per day, named `uploader-YYYY-MM-DD.log`. They're
kept for 30 days. (If you changed `DataDirectory` or set `LogDirectory` in `uploader.json`, they're in
`<DataDirectory>\logs` or `<LogDirectory>` instead: use that path in the command below.) Unless you
chose a log folder outside the program and data folders, it's locked to administrators (Part 11), so copy the file out with PowerShell instead of File Explorer:

1. Open **PowerShell as administrator** (Part 5, steps 1–5).
2. Paste this, change the date to the day of the problem, and press **Enter**:

   ```powershell
   Copy-Item 'C:\ProgramData\SolarEdgeUploader\logs\uploader-2026-12-06.log' 'C:\Users\Public\Desktop\'
   ```

3. The file appears on the desktop. It's copied to the shared desktop, so it shows up whichever account you're signed
   in with, and other accounts on the PC can see it too. That's fine for a log, which holds nothing secret (see
   below). Drag it into the bug report's log box, then delete the copy from the desktop, even if you end up not
   submitting the report.

Also paste the output of `.\SolarEdgeUploader.exe status` (run in `C:\Program Files\SolarEdgeUploader`, Part 12,
step 2; add `--config <file>` if you installed the service with `-ConfigPath`), and say which version you're running.

**What the log contains:** your SolarEdge site ID, your PVOutput system ID, and your production readings. It
**doesn't** contain your PVOutput API key, your SolarEdge Client Secret or your access tokens. Have a quick look
before attaching it anyway.

**Never post** your `uploader.json`, `tokens.dat`, Client Secret, PVOutput API key or an authorisation `code`, in an
issue or anywhere else. (To report a security problem in the program itself, see [SECURITY.md](SECURITY.md).) If you post one by mistake, treat it as exposed, even if you remove it quickly:

1. **Replace it.** Generate a new Client Secret in the SolarEdge developer console, or a new API key in PVOutput's
   settings. Put the new value in `uploader.json` (Part 6). If you set it with a `SOLAREDGE_UPLOADER_…` environment
   variable instead, update that. Then run `Restart-Service SolarEdgeUploader`, and check with
   `.\SolarEdgeUploader.exe test` that it works. If the log or `test` says the SolarEdge authorisation needs
   renewing, run `authorize` again (Part 8). If you posted `tokens.dat` or an authorisation `code`, always replace the
   Client Secret **and** run `authorize` again. (If you installed the service with `-ConfigPath`, add
   `--config <file>` to `test` and `authorize`.)
2. **Remove it from the issue.** Edit the issue or comment to delete it. GitHub keeps the old text in the **edited**
   history, so also open that history (click **edited** next to the date), select the revision that shows the secret,
   and choose **Delete revision from history**. If you can't, ask in the issue for it to be removed.

---

## Reference

### Settings

`uploader.json` is read from beside the exe, from `--config <file>`, or from the file named in the
`SOLAREDGE_UPLOADER_CONFIG` environment variable. Any setting can also be overridden with an environment variable
named `SOLAREDGE_UPLOADER_<Section>__<Key>`, for example `SOLAREDGE_UPLOADER_PvOutput__DryRun`. Restart the
service after editing (`Restart-Service SolarEdgeUploader`), except for `DataDirectory` (see
[Moving the data folder](#moving-the-data-folder)).

Keep `ClientSecret` and `ApiKey` in `uploader.json`, which is locked, not in an environment variable: every account on the
PC can read a machine-wide variable.

The table is grouped the same way as `uploader.json`. A setting written `Section.Key` goes inside that section's
`{ … }` block, as `"Key": value`. For example, `Budget.NoDataWarningHours` is `"NoDataWarningHours": 3` inside
`"Budget": { … }`. The last few settings aren't in any section: they go at the top level of the file, like
`"TimeZone"`.

| Setting | Default | Notes |
|---|---|---|
| **`"SolarEdge": { … }`: your SolarEdge application and what to read** | | |
| `SolarEdge.ClientId` / `ClientSecret` | — | From your Site Access application. Required. |
| `SolarEdge.RedirectUri` | `http://localhost:8765/callback` | Must match the application exactly. |
| `SolarEdge.SiteId` | from `authorize` | Only needed to override the approved site. |
| `SolarEdge.InverterSerials` | all | Sum only these inverters, e.g. `["7E1234B5-67"]`. |
| `SolarEdge.UploadConsumption` | `false` | Also read the site's meters and send consumption (v3/v4), for whole days including the night (on Free, the night is fetched on the first poll after sunrise). Costs roughly a second credit per poll. Leave off if something else already sends consumption. |
| `SolarEdge.UploadVoltage` | `false` | Send inverter AC voltage as v6. Leave off if something else already sends voltage. |
| **`"PvOutput": { … }`: your PVOutput system and how to upload** | | |
| `PvOutput.ApiKey` / `SystemId` | — | Required. |
| `PvOutput.StatusIntervalMinutes` | `5` | Must match your PVOutput system: 5 or 15. |
| `PvOutput.DonationMode` | `false` | Donation accounts: 100 statuses per batch and 90 days of history. |
| `PvOutput.MaxRequestsPerHour` | `20` | PVOutput allows 60/hour per API key (300 with a donation), shared with any other uploader using the key. |
| `PvOutput.DryRun` | `false` | Log what would be sent, send nothing. Nothing is recorded as sent, so turning it off uploads everything for real. |
| **`"Budget": { … }`: SolarEdge credits and when to poll** | | |
| `Budget.Tier` | `Free` | `Free`, `BusinessStarter`, `BusinessGrowth`, `BusinessPro`, or `Custom`. Sets the calls-per-minute limit and whether polling is daylight-only. The log warns if it doesn't match the plan SolarEdge reports. |
| `Budget.MonthlyCredits` / `CallsPerMinute` | tier's | Override the tier's limits (required for `Custom`). SolarEdge's reported allocation is used instead of `MonthlyCredits` whenever the credit balance can be read. |
| `Budget.BillingCycleDay` | `1` | Day of the month your credits reset. Only used if SolarEdge's credit balance can't be read; otherwise SolarEdge's cycle dates are used. |
| `Budget.BudgetFraction` | `0.85` | Share of the monthly credits to plan for. The rest is headroom. |
| `Budget.MinPollMinutes` / `MaxPollMinutes` | `15` / `120` | Bounds on the poll interval. |
| `Budget.DaylightOnly` | Free: on, paid: off | Only poll from the end of the first 15-minute block after sunrise until sunset, plus one final poll after sunset. Night-time generation is never requested either way. |
| `Budget.CountTokenRefreshes` | `false` | Only used when SolarEdge's credit balance can't be read: treat each token refresh (every 2 hours while polling) as costing a credit. SolarEdge's balance already includes anything refreshes cost. |
| `Budget.InitialBackfillDays` | `0` | How far back to fetch on the very first run (0 = today). |
| `Budget.MaxCallsPerPoll` | `6` | Caps catch-up per poll; the rest is fetched on later polls. At least 2 with `UploadConsumption`. At its lowest setting, a poll can make one more to fill an old gap. |
| `Budget.NoDataWarningHours` | `3` | Hours of daylight with no new inverter data before it's treated as an outage: a warning (log and Windows Event Log) and slower polling. 1–24. See [When SolarEdge stops sending data](#when-solaredge-stops-sending-data). |
| `Budget.OutagePollMinutes` | `60` | How often to check SolarEdge during an outage, 1–240. Never more often than the normal interval. |
| `Budget.OverlapMinutes` | `30` | Re-read this much already-fetched data each poll to pick up late SolarEdge values (0–120). |
| **`"Location": { … }`: where the panels are, for sunrise and sunset** | | |
| `Location.Latitude` / `Longitude` | — | Used to work out sunrise and sunset locally (no API calls). Required. |
| `Location.DaylightPaddingMinutes` | `30` | Data is fetched from this long before sunrise to this long after sunset (0–180). |
| **Top level (not inside any section)** | | |
| `TimeZone` | PC's | The site's time zone, IANA or Windows id, e.g. `Australia/Sydney`. |
| `DataDirectory` | `C:\ProgramData\SolarEdgeUploader` | Tokens, credit count, fetched data, sent log. Must be a full path to a folder of its own, because it gets locked to Administrators and SYSTEM with everything in it. A whole drive, a Windows folder, a user's whole folder, or a folder that already holds other files is refused. If `uploader.json` is in it, it has to be directly in it, not in a subfolder. |
| `LogDirectory` | `<DataDirectory>\logs` | Must be a full path if set. The setup script locks it only if it's inside the program or data folder. Anywhere else, other accounts may be able to read the logs, which hold no secrets. If `SOLAREDGE_UPLOADER_LogDirectory` was set when you ran the setup script, that folder is used instead, until you clear the variable and run the script again. |
| `CheckForUpdates` | `true` | Ask GitHub once a day whether there's a newer version, and say so in the log. See [It tells you when there's a new version](#it-tells-you-when-theres-a-new-version). |

### Free-tier credit maths (Sydney, December)

| | Credits |
|---|---|
| Monthly allowance (Free) | 2,000 |
| Planned (`BudgetFraction` 0.85) | 1,700 |
| Final poll after sunset, 1 a day × 31 | 31 |
| Left for polls: ~13.9 h a day (06:00 to sunset) × 31 days → one poll every ~15.5 minutes, so 16 at first | ~1,669 |

The interval is rounded up to whole minutes, so polling every 16 minutes uses slightly fewer credits than the plan
allows. The planner re-plans before every poll, and the unused credits build up slowly. In a December cycle it drops
to the 15-minute minimum after about two weeks, and stays there. A cycle that starts with days of low use (for
example, the service was installed part-way through) gets there sooner. Winter days are shorter, so the same
credits allow the 15-minute minimum from the start. The program re-plans before every poll from
what's actually been used, so a catch-up after downtime just slows polling a little for the rest of the cycle.

All of this is planned from SolarEdge's own credit balance, which the program reads before every poll. That's free,
and it includes any credits used by other apps on the same developer account, so a heavy user elsewhere just makes
polling a little less frequent. Token refreshes (every 2 hours while polling) don't use credits, and if that ever
changed it would show up in SolarEdge's balance too. `CountTokenRefreshes` only matters if the balance can't be read.

If SolarEdge reports the monthly limit is reached, the program stops calling until the credits renew (SolarEdge says
exactly when), but still refreshes its access weekly so the approval doesn't lapse.

### Commands

```
SolarEdgeUploader.exe                       run (as the service, or in a console window for testing)
SolarEdgeUploader.exe authorize             approve access to your SolarEdge site (once; again if it ever lapses)
SolarEdgeUploader.exe authorize --code C --site S   finish an approval by hand (see Part 8)
SolarEdgeUploader.exe validate              check uploader.json and exit
SolarEdgeUploader.exe test                  PVOutput check + one SolarEdge read (1 credit); uploads nothing
SolarEdgeUploader.exe test --no-solaredge   PVOutput check only
SolarEdgeUploader.exe status                version, credits used, last/next poll, today's polling times
(any command)  --config <file>              use a settings file other than uploader.json next to the exe
```

### Logs and data

- `<LogDirectory>\uploader-yyyy-MM-dd.log`: kept for 30 days. Every upload is logged as `>>>` and PVOutput's reply as
  `<<<`. A normal stop or restart logs *"Service stopping"*. If a new *"started"* line has neither that nor a `FATAL`
  line before it, the program was cut off: a crash, or the PC losing power.
- Any line about something still to come (the next poll, a retry, a paused upload) says when it will happen. Times are
  in your `TimeZone`.
- Lines written by a command you ran, not by the service, say so: for example `['status' command: SolarEdge]`.
- Windows Event Log (Application, source `SolarEdgeUploader`): warnings and errors.
- `<DataDirectory>\tokens.dat`: SolarEdge access, encrypted with Windows DPAPI (machine scope), readable only by
  Administrators and SYSTEM.
- `<DataDirectory>\update-check.json`: the newest version found by the daily check.
- `<DataDirectory>\credits.json`: the credit count for the SolarEdge developer account.
- `<DataDirectory>\site-<id>\`: fetch progress (`coverage.json`) and fetched 15-minute data (`buckets\`) for one
  SolarEdge site.
- `<DataDirectory>\pvoutput-<host>-<system>\sent.json`: what's been sent to that PVOutput system.

Because data is kept per SolarEdge site and per PVOutput system, changing either in the config starts afresh instead
of mixing them up. `test` and `status` can be run while the service is running.

### SolarEdge access (approval) details

SolarEdge's homeowner access is OAuth only; there's no long-lived API key. Access lasts 2 hours and is renewed
automatically; each renewal gives a new renewal token, which expires after 14 days without use. The program saves
each new token before using it and renews at least weekly. If access is ever lost (for example the PC was off for
more than two weeks), the log says so: run `authorize` again (Part 8). That's safe while the service is running. If
you approve a *different* site, the service restarts itself on the new site.

SolarEdge's approval redirect only carries `code` and `site_id`, so `authorize` asks for confirmation before replacing
an existing approval with one for a different site.

### Install script details

`install-service.ps1` uses the same config and data paths as the program (including the
`SOLAREDGE_UPLOADER_CONFIG` and `SOLAREDGE_UPLOADER_DataDirectory` overrides). It sets the program folder and the files
directly in it so that Administrators and SYSTEM can change them and everyone else can only read them (nobody else
can read any settings, data or logs in it). It stops first if that folder is a whole drive or holds anything that isn't
part of the program, its settings, data or logs. It replaces the permissions on the
config file and the data folder (and everything in it) with Administrators and SYSTEM only, refuses to install before
`authorize` has been run, installs a delayed-auto-start service with restart-on-failure, and stops if any step fails.
Pass `-ConfigPath <file>` to use a config somewhere else. The service is always installed with an explicit `--config`
and with the data folder pinned in its environment.

The service exits with a non-zero code if it can't continue (no authorisation, or an unexpected error), so Windows'
restart-on-failure actions apply. Expected problems (network, SolarEdge or PVOutput errors) are logged and retried.

### Following a catch-up in the log

After the program has been off for a while, it fetches the missing days from SolarEdge and uploads them to PVOutput,
oldest first. These lines show where it's up to:

| Line | What it tells you |
|---|---|
| *Catching up: …* | The goal: which period is missing, how many polls it takes, and about when the last one is. |
| *Catch-up, next step at …* | Which period is fetched next, and when. |
| *Uploaded … statuses to PVOutput, \<first\> to \<last\>* | Exactly what PVOutput has just accepted. Check these times on your PVOutput graph. |
| *Catch-up progress: …* | How far it has got with SolarEdge and with PVOutput. |
| *PVOutput uploads paused: … Continuing at …* | It has used its PVOutput requests for this hour (`PvOutput.MaxRequestsPerHour`). Normal after several days off. |
| *Caught up: …* | Everything has been fetched **and** uploaded. |

To see only these lines for today, in an administrator PowerShell:

```powershell
Select-String 'Catch|Caught|Uploaded|paused|Next SolarEdge' "C:\ProgramData\SolarEdgeUploader\logs\uploader-$(Get-Date -Format yyyy-MM-dd).log" | ForEach-Object Line
```

### Moving the data folder

The service's data folder is pinned when it's installed, so editing `DataDirectory` and restarting isn't enough. In an
administrator PowerShell, in the program folder:
1. `Stop-Service SolarEdgeUploader`.
2. Change `DataDirectory` in `uploader.json`. If you set `SOLAREDGE_UPLOADER_DataDirectory` in this shell, update or
   remove it too, because it takes precedence.
3. `.\SolarEdgeUploader.exe status` (add `--config <file>` if your config isn't beside the exe): this creates the new
   folder and locks it to Administrators and SYSTEM before anything is put in it. Check that it shows no
   "Couldn't restrict" warning.
4. Copy the old folder's contents into the new one. That keeps the SolarEdge access, the credit count, the fetched
   data and what's already been sent. To start afresh instead, copy just `credits.json` (so this month's credit count
   isn't lost), then run `.\SolarEdgeUploader.exe authorize` (with the same `--config`). A fresh start fetches from
   today only; anything the old folder hadn't uploaded stays there unless you set `Budget.InitialBackfillDays` before
   the first poll (PVOutput accepts up to 14 days, or 90 with a donation).
5. Re-run `.\install-service.ps1`, with the same `-ConfigPath` if you used one when installing. It re-secures
   everything in the folder, checks for the SolarEdge access, updates the pinned folder and restarts the service.

### How it works in detail

See [docs/design.md](docs/design.md).

### Building

To change the code, see [CONTRIBUTING.md](CONTRIBUTING.md).

```
dotnet test
dotnet publish src/SolarEdgeUploader.Service -c Release -r win-x64 -o publish
```

GitHub Actions builds and tests every push and pull request. Pushing a `v*` tag attaches the zipped exe and its checksum
to a GitHub release, with a signed record (attestation) of how it was built.

### Releasing

1. Bump `<Version>` in `Directory.Build.props` and add a `CHANGELOG.md` entry, in the PR.
2. After it's merged: `git checkout main && git pull && git tag vX.Y.Z && git push origin vX.Y.Z`.

## Licence

Apache License 2.0. See [LICENSE](LICENSE). Not affiliated with SolarEdge or PVOutput.
