# DBA Dash Visualizer

DBA Dash Visualizer opens SQL Server execution plans (`.sqlplan`) and deadlock graphs (`.xdl`) in the same graphical
viewers that are built into DBA Dash.  It is a small app of its own, for when you have a plan or a deadlock graph and no
DBA Dash: no repository, service, SQL Server connection or monitored instance is needed.

- **Execution plans** - the plan as a graph, with operator details, warnings, missing indexes, parameters, waits and insights.
- **Deadlock graphs** - the graph, the processes and resources involved, and findings.
- Several plans open on tabs of one window, so they can be compared; the same goes for deadlock graphs.

What needs DBA Dash - the AI analysis, collecting the current plan for a deadlocked statement from the instance, and the
Query Store lookup - isn't offered in the Visualizer.

## Requirements

- 64 bit Windows 10 or later.
- The [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (x64).  The setup program installs it for
  you if it's missing, including when winget runs it.

## Install

**Setup program.**  Download `DBADash_Visualizer_Setup_<version>.exe` from the
[latest release](https://github.com/trimble-oss/dba-dash/releases/latest) and run it.  It installs in a few seconds, for your
user only, so it needs no administrator rights: no questions, and no windows to click through.  It adds DBA Dash Visualizer to
your Start menu and to *Installed apps*, and installs the .NET Desktop Runtime if you don't have it.  This is the one that
updates itself.

**MSI, for all users.**  `DBADash_Visualizer_Setup_<version>.msi`, from the same page, asks whether to install for you only or
for everyone who uses the machine.  *Just me* is the same as the setup program.  *Everyone* installs under Program Files and
needs administrator rights.  The app still updates itself, but installing an update asks for administrator permission, and
updates it for every user.  To install for everyone without the dialogs - from a deployment tool, say:

```
msiexec /i DBADash_Visualizer_Setup_<version>.msi /qn ALLUSERS=1
```

Add `VELOPACK_INSTALLDIR="D:\Apps\DBADash_Visualizer"` to install somewhere other than Program Files.  Each user turns on the
*Open with* entries for themselves, from the Settings menu: they are per user, whichever way the app was installed.

**Zip.**  Download `DBADash_Visualizer_<version>.zip` from the same page and extract it to a folder of your choice.  Run
`DBADashVisualizer.exe`.

**winget.**

```
winget install Trimble.DBADashVisualizer
```

The winget package installs the setup program, silently, so it is the same as the setup program: a Start menu entry, an
*Installed apps* entry, and an app that updates itself - `winget upgrade` works as well.  It is added to the winget repository some
time after each release.

## Using it

- Run `DBADashVisualizer.exe` and choose a file, or pass the files on the command line:
  `DBADashVisualizer.exe MyPlan.sqlplan MyDeadlock.xdl`.  Dragging files onto a window opens them too.
- **Open from Explorer.**  From the Settings menu of either viewer, choose *Open .sqlplan Files with DBA Dash Visualizer*
  (or the `.xdl` equivalent) to offer it in Explorer's *Open with* menu.  Windows doesn't let an app make itself the
  default: choose *Make DBA Dash Visualizer the Default* to go to Settings > Default apps and pick it there.
  The same can be done from a command line - `DBADashVisualizer.exe --RegisterFileAssociation`, and
  `--UnregisterFileAssociation` to take it away.  This is per user and needs no elevation.
- Files opened from Explorer, several at once, all open in the one running copy.
- **Start menu.**  The setup program, and so the winget package, adds a Start menu entry.  The zip doesn't.  Choose *Show in Start Menu* from the
  Settings menu of either viewer, or run `DBADashVisualizer.exe --CreateStartMenuShortcut`, to add one for your user; choose it
  again, or use `--RemoveStartMenuShortcut`, to take it away.  If you move the app to another folder, the shortcut is pointed at
  the new one the next time it runs.

The DBA Dash GUI has these viewers too, and registers its own entry for the same file types.  Both can be offered side by
side.

## Grid files

A grid file - a result set saved from DBA Dash or SSMS, or JSON records such as a log - opens in a grid.

- **Dates and times** show seconds and milliseconds.  Right-click a cell or a column header and choose *Date and Time Format*
  to show them another way, or enter your own .NET format under *Custom...*.  The choice is remembered for the next time
  the Visualizer opens.
- **Reload** reads the file again, to show what has been added to it - such as a log that is still being written to.  The
  filter stays on, but the grid starts again at the top.
- **Watch** does the same whenever the file changes, checking it every couple of seconds, until it is turned off.
- **View File Text** shows the file itself - the JSON or XML as it was written - in the code viewer.  The viewer's
  *Format* button indents it, which helps with a file written all on one line; click it again to see the file as written.
  A file of more than 50 MB of text (once decompressed, for a .gz) asks before it's shown.
- **Nested JSON.**  A column whose values are all JSON objects or arrays is shown as links - nested JSON in a file's records,
  or JSON held as text, such as a log property that is itself JSON.  Click one to see it, indented, in the code viewer, or Ctrl+click
  it to open it as a grid.  Clicking *Format* off shows the text as the cell holds it: for JSON held as text, as it was
  written; for a nested object or array, on one line, as the grid keeps it - the file's own text is *View File Text*.
  Right-click any cell of JSON for *View JSON*, or *View as Grid* to open it as a grid of its own on a new tab, where it can
  be filtered and sorted like the rest, and its own nested JSON opened the same way.

## Charts

Any grid - a result set from SSMS, a grid file, a sheet of a workbook - can have charts above it.  Choose *Add Chart...* from the
*Charts* button on the grid's toolbar.  It's the same dialog as for a custom report in DBA Dash: line, column, stacked column, stacked
area, scatter and pie charts, with a preview.  It starts with a chart picked from the grid's columns, to use or change.

- A chart is drawn from **the rows the grid is showing**.  Filter the grid and its charts follow, as they do when *Watch* finds new rows.
- *Edit* and *Remove* are above each chart, and **+** gives one chart all of the space.  *Show Charts* on the *Charts* menu hides them
  without removing them.
- Right-click a chart to copy or save it as an image, or to copy or export the data it's drawn from.
- Charts are **remembered** for the next result set with the same columns, so running a query again brings them back.  They are kept,
  per user, in `%LOCALAPPDATA%\DBADash\GridCharts`.
- A chart can have up to 20,000 points.  With more rows than that, filter the grid - or use a pie chart, which adds the rows up by
  category.
- Where the series come from a column with more than 100 values, the 99 with the largest totals are shown and the rest are added together as *Other*.

## Excel workbooks

An Excel workbook (`.xlsx` or `.xlsm`) opens in a grid too - with a list of its sheets to pick from, where more than one has data.
Macros aren't run, and Excel isn't needed.

It's a quick way to get a spreadsheet into SQL Server.  Right-click the grid and choose *Save Table*:

- **Script Data Table** gives a `CREATE TABLE` and the `INSERT`s for a temp table, to copy into a query window.  **Script Grid** does
  the same for the columns showing, as they are named in the grid.
- **From Data Table** / **From Grid** connect to a database and save straight to a new or existing table - better for a lot of rows.

Both use the rows the grid is filtered to.  How a sheet is read:

- The first row with anything in it is the column names, so delete a title above the table first.  Blank rows are left out.  Hidden
  rows, columns and sheets are included.
- A column is a number, date, time or true / false where every value in it is one in Excel, and text otherwise.  Text isn't
  converted, so a code such as `00123` that is text in Excel keeps its zeros.
- A formula is read as the result Excel last saved.  An error, such as `#N/A`, is `NULL`.
- A workbook with a password, or in the older `.xls` format, can't be read: save it as an `.xlsx` without one.

*Reload* and *Watch* read the workbook again, as for any grid file - for a workbook of several sheets they are above the list.

## Settings

Kept per user in `%LOCALAPPDATA%\DBADash\Visualizer\settings.json`.  Most are the choices made in the viewers' Settings
menus - the layout, edge widths and so on.  Two are edited by hand:

| Setting | Values | Default |
|---|---|---|
| `Theme` | `Default`, `White`, `Dark` | Follows the Windows light / dark app setting |
| `CheckForUpdates` | `true`, `false` | `true` (also set from *About*) |

The log is `%LOCALAPPDATA%\DBADash\Logs\DBADashVisualizer-<date>.json`, in Serilog's compact JSON format - open it in the
Visualizer to see it as a grid.

## Updating

At most once a day, a few seconds after it starts, the Visualizer asks GitHub whether there is a newer release and says so
if there is.  What it does about it depends on how you installed it:

- **From the setup program:** choose *Install Update*.  It downloads the update, showing progress, and installs it when you close
  the Visualizer - your windows aren't closed to do it.  Only what changed is downloaded when it can be.
- **From the MSI, for everyone:** the same, except that installing asks for administrator permission.  The update is for every
  user of the machine.
- **From the zip:** choose *Download*, then extract the new zip over the old folder (close the Visualizer first).
- **With winget:** the same as the setup program, as that is what winget installs.  `winget upgrade Trimble.DBADashVisualizer`
  works as well.

*Skip This Version* stops it mentioning that version again.  Switch the check off in *About*, or look now with *Check for
Updates* in the Settings menu.

## Uninstall

**Setup program or MSI:** uninstall *DBA Dash Visualizer* from *Installed apps*.  That removes the app, its Start menu entry and
any *Open with* entries it added for the user uninstalling it.  For an install for everyone, other users' *Open with* entries
are left behind; they are harmless, and go if the user unticks them before the app is removed.

**Winget:** `winget uninstall Trimble.DBADashVisualizer`, which is the same as uninstalling from *Installed apps*.

**Zip:** if you registered it for files or added it to the Start menu, undo that first - run
`DBADashVisualizer.exe --UnregisterFileAssociation` and `--RemoveStartMenuShortcut` - as deleting the folder doesn't remove them.
Then delete the folder.

Delete `%LOCALAPPDATA%\DBADash\Visualizer` to remove the settings, whichever way it was installed.

## For maintainers

The Visualizer is released with DBA Dash, at the same version.  The release is three steps:

- Run the *Tag and Create Release* workflow (step 1 below).
- Run `Scripts/Complete-Release.ps1` on the corporate network.  It does steps 2 and 3 for the Visualizer, and the same for the
  GUI installer (see [GUIInstaller.md](GUIInstaller.md#for-maintainers)), against the draft release, then checks that every file
  the release should have is there and nothing unsigned is left.  Run again, it skips the signing if it's done.
- Review and publish the draft (step 4), then do winget (step 5).

What each step does, and the scripts to run one on its own:

1. **Build.**  The *Tag and Create Release* workflow runs `Scripts/Publish-Visualizer.ps1 -Unsigned`, which publishes the app,
   removes the debug symbols, checks that nothing that belongs to the rest of DBA Dash (the service, SMO, the AWS SDK...) came
   along, and creates `DBADash_Visualizer_<version>-unsigned.zip`.  That is added to the draft release with the other two
   zips.  CI runs the same script, without the zip, so a reference that pulls in more than it should fails the build.
2. **Sign.**  `Scripts/SignRelease.ps1` signs `DBADash*.exe` in each `-unsigned.zip` of the draft release - including
   `DBADashVisualizer.exe` - and uploads `DBADash_Visualizer_<version>.zip` alongside.  The in-app update check only offers a
   release with a zip that isn't `-unsigned`.
3. **Installer.**  Run `Scripts/Pack-Installer.ps1 -App Visualizer -Upload` on the corporate network, after step 2.  It takes the
   Visualizer zip from the draft release, packs it with [Velopack](https://velopack.io) (`vpk`), signs what identifies the app -
   `DBADashVisualizer.exe` if the zip didn't already have it signed, Velopack's launcher stub and updater (`Squirrel.exe`) and the
   setup and .msi - through `SignFiles.exe`, checks the signatures, and adds these to the draft release:
   `DBADash_Visualizer_Setup_<version>.exe`, `DBADash_Visualizer_Setup_<version>.msi` (`-NoMsi` leaves it out), the `DBADash_Visualizer-<version>-full.nupkg` package (and a `-delta.nupkg` against
   the previous release, if there is one), and the feed files `releases.win.json`, `RELEASES` and `assets.win.json` that installed
   copies read to find updates.  Velopack has to do the signing itself, part way through building, and the tool takes about half a
   minute a file, so it signs only those few files - the whole thing takes around 6 minutes.  Try it out without signing or
   uploading using `-ZipPath <zip> -SkipSigning`.  The setup's splash and the .msi's artwork are in `Assets\Installer`, drawn
   from the apps' logos by `dotnet run Scripts/InstallerArt.cs` - run it again after changing a logo.
4. **Publish** the release.  Installed copies find the update from the feed of the latest published release.
5. **winget.**  Once the release is published, `Scripts/New-WingetManifest.ps1 -Version <version>` downloads the signed setup
   program, works out its hash, writes the manifest under `DBADashBuild\winget` and validates it with `winget validate`.  The
   manifest runs the setup with `--silent` (it installs for the user, and doesn't start the app), and finds the install again by
   its *Installed apps* product code.  It doesn't declare the .NET Desktop Runtime as a winget dependency - the setup already
   installs it if it's missing (see Requirements), and winget's own dependency resolution turned out not to recognise an
   already-installed runtime as satisfying it, downloading it again needlessly.  Submit the
   result to [microsoft/winget-pkgs](https://github.com/microsoft/winget-pkgs) as a pull request, or with
   [`wingetcreate submit`](https://github.com/microsoft/winget-create).  The script doesn't submit anything itself.

The winget package hasn't been through winget's own review yet.  Install, upgrade and uninstall have been tried with
`winget install --manifest` / `winget upgrade --manifest` against a release on a fork - including upgrading a copy that had
already updated itself in the meantime - so it's only the real submission and the community index that are untested.

To try the installer channel before publishing, build both versions with `Pack-Installer.ps1 -App Visualizer -ZipPath <zip>
-SkipSigning`, install the earlier setup, and set the environment variable `DBADASH_VISUALIZER_UPDATE_FEED` to the folder that
holds the later one's output before starting the app: it then looks there for updates instead of GitHub.

The code is in `DBADashVisualizer` (the app: start-up, updates, About) and `DBADash.Viewers.GUI` (the viewers, which the DBA
Dash GUI uses too).
