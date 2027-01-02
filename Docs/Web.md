# DBA Dash on the web (preview)

A web version of DBA Dash with the same tree, tabs and date range as the Windows app. It is an addition to DBA Dash, with a download of its own: `DBADash_Web_<version>.zip`.

The tabs show the same data as the Windows app, with its status colors, links and drill-down. The Reports folders have the system reports and your custom reports, with their parameters and Excel export. These still need the Windows app:

- On the job Timeline: plan mode, for trying out schedules, and setting the busy hours.
- In query plans and deadlock graphs: AI analysis and comparing plans.
- On Object Execution: Query Store, and a baseline from another server or for dates that you choose.
- On Performance: a baseline from another server or for dates that you choose, and the charts' other measures.
- Changes, such as acknowledging, thresholds and notes. Starting and stopping jobs, killing sessions and forcing plans can be [turned on](#make-changes-on-instances).

Query plans and deadlock graphs open from Running Queries, Query Stats, the Deadlocks reports and custom reports. They are drawn as in the Windows app. A plan has to have been collected, unless you let people [read from the instances](#read-from-instances-and-collect-now).

The Timeline tab shows when SQL Server Agent jobs or elastic jobs ran, as in the Windows app. Drag to move through time, and hold Ctrl and turn the mouse wheel to zoom. Double-click a run for its steps and messages. On a slow connection to the web app, dragging can lag: the timeline is drawn on the server.

To filter a table, click the funnel in a column's heading. Tick values and choose **Show only these** or **Hide these**, or compare to a value that you type. You can also right-click a cell to show only its value, hide it, or show what is above or below it. Hold Shift for the browser's own menu. Each filter is shown above the table: click × to remove it. Column filters work with the Filter box, apply to the Excel export, and are kept when you refresh or come back with the browser's back button. They only look in the rows that were read, which is at most 10,000: the table says if there are more.

Under a table, **Columns** chooses what is in it, including columns that aren't usually shown, and hides the empty ones. Columns that you hide are listed above the table: click × to show them again. **Copy or save** has the rows and columns that are shown, from every page of the table: to paste in a spreadsheet, or as CSV, JSON or Markdown. CSV and JSON have exact numbers, and the others have them as they are shown. Dates are in the time zone you chose. In CSV and in what you paste in a spreadsheet, text that could be read as a formula has an apostrophe in front of it, unless you copy a single cell. Right-click a cell to copy it or its row, and use the funnel to copy a column. The Excel export has the columns that are shown too.

**Group by**, also under a table, counts the rows with the same values in one or more columns. For each group it can have the sum, average, lowest and highest of other columns, how many different values they have, and the percentage of the total. **Group by this** in a column's funnel does it in one click. The table changes as you tick: click away from the menu when you are done, and × next to **Grouped by** to stop grouping. Click a count to see the rows of its group, or a value to see all the rows with it, and **Back to groups** to go back. Groups are of the rows that match your filters. They can be sorted, filtered, copied and saved like any other table, and the Excel export has them while they are shown.

Drag a heading to move its column, and drag the right edge of a heading to change the width. Double-click the edge to reset it. You can also type a width in the column's funnel, or leave it empty for as wide as it needs to be. **Freeze to here** in a column's funnel keeps the columns up to it in view when you scroll sideways, as long as they leave enough room for the others. Your browser remembers the columns, order, widths and freezing of each report for next time, for everyone who uses that browser profile. It doesn't remember filters, groups, or the columns that **Hide empty** hid. **Reset** under **Columns** puts a table back as it was.

Insights are shown above the charts on Performance, and above the queries in a Running Queries snapshot, as in the Windows app. Their links open the tab, session or time they are about, or filter the snapshot. Click a Session ID in a snapshot for insights on that session. **Previous**, **Next** and **Get latest** move between snapshots. **Collect now** takes a new one and shows it. Click the Insights heading to hide them: your browser remembers that for each report.

The dashed lines on the CPU, Waits, IO and Blocking charts of Performance are the baseline: the median of the same hours in the previous 4 weeks. They need at least 2 weeks of data, and aren't there for a range of more than a week. Clear Baseline to hide them. The line on IO is MB/sec for the instance, so a database doesn't have it.

On Object Execution, click an object to show its chart above the list, and choose what is in it with Measures. Filter finds any part of a schema or object name. Choose a Baseline to compare the list and the chart to an earlier period, or to the median of the last 4 weeks.

Waits has a row for each type of wait, under a chart of them all over time. Click a wait, in the list or in the chart, to add a chart of it, and choose what is in that with Measures. Close its chart, or click it in the list again, to take it away. Baseline works as it does on Object Execution: the dashed line on the chart of all the waits is what they came to in total. Waits that there were only some of in the baseline are at the end of the list. Help opens a page about the wait on sqlskills.com.

The baseline, the measures and the wait or object that you choose on Waits and Object Execution are still chosen when you go to another tab and come back, and for other instances, until you close or reload the page. An object is only still chosen where you chose it, as other instances don't have the same ones.

On Slow Queries, click a group to split it by the next thing (instance, database, app, client, object and so on), and a count to list the queries it counted. In that list, the object opens Object Execution. **While Running** (or the session ID) opens each running queries snapshot taken while the query ran, with its waits and plan at the time.

To go the other way, click a Session ID in a Running Queries snapshot. Under the session are the same tabs as in the Windows app's session window. **Slow Query Capture** has the batch or procedure call once it has completed, with the values of its parameters, so that you can run it again. It needs slow query capture to be set up, and the call to have taken long enough to be kept. **Batch Text** and **Text** have what was running, **Session History** has the earlier snapshots of the same request or transaction, and **Waits** has what the session has waited for. **Overview** has everything that was collected about the session.

The other tabs are there when there is something for them:

- **Object Execution** and **Schema History**, when it was running a procedure or other object that is in the repository. Schema History shows each change to the object, line by line. It needs schema snapshots to be set up.
- **Query Stats**, when the query has a query hash.
- **Wait Resource**, when it is waiting for something in particular. **Decipher from the instance** finds the table or index that is part of. It needs the access to [read from instances](#read-from-instances-and-collect-now), and **Script** has a script to run yourself instead.
- **Blocked Sessions** and **Blocking Chain**, when it is blocking others or is blocked.
- **Query Store**, when it is on for the database. It needs the access to [read from instances](#read-from-instances-and-collect-now).

Click a point, bar or slice of a chart to open what is behind it, where the tooltip says that you can: the queries behind Query Stats, the deadlocks behind the deadlock charts, what was running at a time on Running Queries and on the Blocking chart of Performance, and the object on its Object Execution chart. The charts of custom reports with a drill-down work the same way. From the keyboard, tab to the chart, choose a point with the arrow keys, and press Enter.

The browser's back button, or the one on the mouse, goes back over what you opened: it closes a query plan, returns from a drill-down, then goes to the tab before. After the page is reloaded, a tab starts from its first report again.

A report shows at most 10,000 rows of each result, and says so when there are more.

## Read from instances and collect now

The web app reads the repository, and never connects to the monitored instances. If you allow it, it can also ask the DBA Dash service to do these, for the people you choose:

- **Collect now** runs a collection without waiting for its schedule: from the button on a report, or for any collection on Collection Dates. If the collection is turned off for the instance, it asks before it runs it. A panel in the corner of the page shows how it is going and when it is done, and the report is loaded again.
- **Read from the instances** adds live query plans to Running Queries, the Top Queries and Forced Plans tabs for Query Store, and the current definitions of the tables in a query plan. Without it, the definitions are from the schema snapshots, if you collect them.

Nothing here changes an instance, but it is work for it. Each person can have three requests waiting at a time, and most collections can't be run on an instance again within 30 seconds. Top Queries waits for you to choose Run.

These need:

1. Messaging enabled in the service, as for the Windows app.
2. Permission for the web app to send the messages, from someone who looks after the repository. Until then, nobody is offered them:

    ```sql
    GRANT IMPERSONATE ON USER::WebMessaging TO WebApp;
    ```

    `WebMessaging` is a user without a login that can only send these messages. To turn them all off again, use `REVOKE` instead, with `FROM`. It applies within a minute.
3. The action chosen in someone's access profile. It is for that profile's instances only. Administrators have them all.

The web app's log has who asked for what, on which instance.

## Make changes on instances

These are separate from the ones above, and each is chosen on its own in an access profile:

- **Start and stop jobs** adds Start to Job Status, with a choice of the step to start from, and Stop to Running Jobs. They are for SQL Server Agent jobs, not elastic jobs. The web app says that a job was started, not how it went: use Collect now on Running Jobs or Job Status for that.
- **Kill sessions** adds Kill to a Running Queries snapshot that is less than 5 minutes old. The DBA Dash service checks that the session is still running the same request before it kills it, as for the Windows app.
- **Force query plans** adds Force and Unforce to the Query Store tabs: on Top Queries grouped by plan, and on Forced Plans. It needs **Read from the instances** too, to see them.

Each one asks first, with the name of the instance and what will be changed. Their access is checked again when they confirm. The change is logged in the repository with their name before it is sent, and isn't made if it can't be logged. How it went is shown in the corner of the page, and added to the log. The Killed Sessions report has the sessions, and User Actions has the jobs. Forced plans are in the same log as the Windows app's.

If the service doesn't reply, the web app says that the change might have been made, and logs it as unknown. Check before you try again.

These need:

1. The service to allow it, in the service configuration tool, as for the Windows app: the jobs that can be run, killing sessions and forcing plans.
2. Permission for the web app, from someone who looks after the repository. Run only the ones you want:

    ```sql
    GRANT IMPERSONATE ON USER::WebJobs TO WebApp;
    GRANT IMPERSONATE ON USER::WebKillSession TO WebApp;
    GRANT IMPERSONATE ON USER::WebPlanForcing TO WebApp;
    ```

    To turn one off again, use `REVOKE` instead, with `FROM`. It applies within a minute.
3. The action chosen in someone's access profile. It is for that profile's instances only. Administrators have them all, so a grant gives it to them straight away.

## How access works

Three things decide what someone can do:

| | Set by | |
|---|---|---|
| Who they are | Windows, or your identity provider through OpenID Connect (Microsoft Entra ID, Okta, Keycloak...) | The web app never sees or stores a password |
| What they can do | The permission level in their access profile, which is a database user in the repository | SQL Server applies it: each query runs as that user |
| Which instances they see | The instances or tags in their access profile | The web app applies it, to every query |
| What they can do on the instances | The actions in their access profiles, for the instances of each | The web app applies it, to every request |

Someone who signs in but matches no access profile has no access.

Administrators are set on the web server. They see every instance, and give everyone else access on the Access page, which is in the menu under their name.

## Set up

You need a Windows server with the [.NET 10](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) ASP.NET Core and .NET runtimes, and a repository that has been updated to the same version of DBA Dash. The Hosting Bundle has both runtimes.

1. Extract `DBADash_Web_<version>.zip` to a folder that only administrators can change, such as `C:\Program Files\DBADashWeb`. A folder made in `C:\` can be changed by anyone who signs in to the server, so setup changes its permissions to only let them read it. It can't do that for a folder that the web app's folder is in, and warns you instead. Don't use the folder of the DBA Dash service.
2. On the server, run `DBADashWeb.exe --setup`. It asks for an administrator if you aren't one.
3. Setup opens in your browser. It asks for the repository, the address and certificate, how people sign in, and who the administrators are, and tests what you enter. With Windows sign-in, the administrators start with you. A group is better in the long run, as it changes with your team.
4. Check the Review page, and choose Set up. It installs and starts the Windows service `DBADashWeb`.
5. Open the web app as one of the administrators, and [give people access](#give-people-access).

Run setup again to change these. It starts from the settings there are, and doesn't show passwords or secrets. The settings from before are kept in `appsettings.local.previous.json`.

Setup is a program of its own that ends when you close it. Its pages are only available on the server, to the browser that opened the address it gives, which works once.

If you build DBA Dash yourself, set up the service from the folder that `Scripts\Publish-Web.ps1` makes, not from `bin`. A build has only some of the files, and the service can't read the rest, so setup won't install it from there. Later, `.\Scripts\Publish-Web.ps1 -Install` builds it again and upgrades the service on your computer to it. Your settings are kept.

### Upgrade

The web app and the repository should be the same version. A patch release, such as 4.28.1 after 4.28.0, doesn't matter. If they are different, the web app shows a notice at the top of the page. Administrators are told whether to upgrade the web app or the DBA Dash service, and how.

Upgrade the DBA Dash service first, as that updates the repository. Then run this as an administrator, in the web app's folder:

```powershell
powershell -ExecutionPolicy Bypass -File .\UpgradeDBADash.ps1
```

It gets the latest release, or the one you give it, such as `-Tag 4.28.1`. It then carries on with the upgrade script that comes with that release, which checks for what the new version needs, such as a later version of .NET, before it changes anything. It stops the web app's service while it replaces the files, and starts it again. Your settings are kept.

### The account the web app runs as

By default this is `NT SERVICE\DBADashWeb`, an account that Windows makes for the service. It has no password. To a SQL Server on another computer it is the computer's account, such as `DOMAIN\WEB1$`. Setup gives that login the `WebApp` role in the repository, which is all it needs. If you don't have permission to do that, setup gives you the SQL for someone who does.

The computer has to be in a domain for that, unless SQL Server is on it too. Otherwise use a SQL login, and add it to the role before running setup:

```sql
CREATE LOGIN DBADashWeb WITH PASSWORD = '<password>';
CREATE USER DBADashWeb FOR LOGIN DBADashWeb;
ALTER ROLE WebApp ADD MEMBER DBADashWeb;
```

Setup can also use a group managed service account. To use an ordinary account, change it in Services after setup, then run setup again for its permissions.

If the repository is in an availability group, create the login on each replica.

### Check that it works

`DBADashWeb.exe --check` looks for what would stop the web app from working, and says how to put it right. Run it as an administrator. It doesn't change anything.

The web app's log is in its `Logs` folder, in a file for each day. The last 31 files are kept, and a busy day can have more than one. It has who opened the web app, from which address and with which access profiles, and anything that was refused. To keep them for longer, or somewhere that the web app's account can't change, have your log collection read them, or change `serilog.DBADashWeb.json`. An upgrade replaces that file. When it starts, it warns there if its login is in `sysadmin`, or if one of the permission levels is in `db_owner`.

## Settings

Setup writes these to `appsettings.local.json`, next to `DBADashWeb.exe`. You can also edit it, for the settings that setup doesn't ask about. Restart the service after a change. It won't start if the access settings are incomplete.

```json
{
  "Address": "https://dbadash.example.com",
  "Certificate": "dbadash.example.com",
  "ConnectionStrings": {
    "Repository": "Server=REPOSITORY1;Database=DBADashDB;Integrated Security=true"
  },
  "Authentication": { "Mode": "Windows" },
  "Access": {
    "Administrators": { "Groups": [ "DOMAIN\\DBA Team" ] }
  }
}
```

Settings can also be environment variables starting `DBADASHWEB_`, with `__` between the levels, such as `DBADASHWEB_ConnectionStrings__Repository`. To keep a secret out of the file, run `DBADashWeb.exe --encrypt` on the web server, enter the value, and use the `dpapi:...` text it gives you as the setting. It only works on that computer, but any account that can sign in to it could decrypt it, so limit who can read the file as well.

### Address and certificate

The web app is only available over HTTPS.

**Address** is what people open, such as `https://dbadash.example.com` or `https://server1:5443`. The app listens on its port, and answers to its name and the server's own names. With `https://localhost`, it only works on the server itself. Setup can allow the port through Windows Firewall.

**Certificate** is one of these:

- The name a certificate is for, as in the example. It has to be in the Personal certificate store of the computer, or of the account the web app runs as. When there is a renewed one, the web app uses it within an hour, without a restart.
- The thumbprint of a certificate in the computer's Personal store. Change it when the certificate is renewed.
- Blank for a self-signed certificate, which the web app creates, and renews every two years.

The account the web app runs as needs permission to read the certificate's private key. Setup gives it that. A renewed certificate can have a new key, which needs it again: run setup, or in the computer's Certificates console use All Tasks > Manage Private Keys.

Browsers warn about a self-signed certificate until the computer trusts it. That is fine to try the web app out. For everyday use, use a certificate from your organization's certificate authority, so people don't get used to ignoring the warning. If you can't, deploy `%ProgramData%\DBADash\Web\web-https.cer` to people's computers as a trusted root certificate, with Group Policy or by running this as an administrator:

```powershell
Import-Certificate -FilePath web-https.cer -CertStoreLocation Cert:\LocalMachine\Root
```

Deploy it again when the certificate is renewed, or when a new one is made because the address changed. Never copy the `.pfx` file next to it, which has the private key. `CertificateFolder` keeps these files somewhere else.

For more control, use `Kestrel:Endpoints` and `AllowedHosts` as for any ASP.NET Core app. Those endpoints are used instead of the port in Address.

Set `Hsts` to `true` to have browsers refuse HTTP for this host name for a year. It applies to every site with that name, whatever the port, so don't use it if the server has other sites that use HTTP.

### Windows sign-in and Kerberos

With Windows sign-in, browsers use Kerberos where they can, and otherwise NTLM. Someone on your network who gets a person's computer to connect to theirs can pass on an NTLM sign-in to the web app, and use it as that person. To stop that, set `KerberosOnly`, which setup has a choice for too:

```json
"Authentication": { "Mode": "Windows", "KerberosOnly": true }
```

NTLM is then refused, with a page that says why. For Kerberos to work:

- People's computers and the web server are in the same domain, or ones that trust each other.
- People use the server's own name, such as `https://web1.example.com`. For another name, or if the service runs as a group managed service account, a domain administrator registers the name for the account: `setspn -S HTTP/dbadash.example.com DOMAIN\WEB1$`. Use the computer's account for `NT SERVICE\DBADashWeb`.
- They aren't on the web server itself, where Windows uses NTLM. An IP address or `localhost` uses NTLM too.

Try it from another computer before you rely on it. If you need sign-ins from outside the domain, use OpenID Connect.

### Administrators

`Access:Administrators` has the `Groups` and `Users` who can use the Access page. At least one is needed. With Windows they are `DOMAIN\Name` or a SID. With OpenID Connect, groups are the values in the group claims, which for Entra are group object IDs or app role names, and users are user names.

They have the level "Read only, with custom and security reports". Set `Access:Administrators:DatabaseUser` to give them another.

Set `Access:AllowChanges` to `false` to turn off the Access page. The profiles that are there still apply.

## Give people access

On the Access page, add a profile and choose:

- **Who it is for.** Windows groups and users are looked up as you add them, and still match if they are renamed. With OpenID Connect, enter a group as its value in the group claims. Upper and lower case don't matter, unless `CaseSensitive` is set (see [OpenID Connect](#openid-connect)).
- **What they can do.** The levels are Read only, Read only with custom reports, and Read only with custom and security reports.
- **What they can do on the instances.** Nothing, unless you choose something: see [Read from instances and collect now](#read-from-instances-and-collect-now).
- **Which instances they see.** All instances includes ones added later. Otherwise choose tags, instances or both, and the page says which instances match. In a set of tags, tags with different names must all match and tags with the same name are alternatives, as for alert rules. An Azure SQL server's name covers all of its databases.

If someone matches more than one profile, the first decides what they can do. Other matching profiles with the same level add their instances. Ones with another level don't, so put the profile with the most access first.

What someone can do on instances comes from every profile that matches, whatever its level, for that profile's instances that they can see. So one profile can show someone every instance, and another let them collect from the test servers.

**If you restrict by tag, anyone who can edit tags in the Windows app can change what those people see.** List the instances if that matters.

Check a person shows what someone would get, and which profiles gave it to them. Changes shows the last changes and who made them. They are in the repository's user action log too.

Changes to access and to tags apply within a minute, also to pages that are open. If someone had no access to begin with, they reload the page. Changes to someone's groups in Windows or your identity provider apply when they next sign in, which is at most `Authentication:SessionHours` (8 by default) later. To remove someone straight away, take their group or user out of the profile.

Anyone who can change the `Web` schema of the repository, such as a member of `db_owner`, can change who has access. The roles for people who use the Windows app don't include it.

### Your own permission levels

To make another level, create a user without a login in the repository, add it to the roles you want, and let the web app use it. It is then on the Access page:

```sql
CREATE USER PaymentsReports WITHOUT LOGIN;
ALTER ROLE AppReadOnly ADD MEMBER PaymentsReports;
GRANT IMPERSONATE ON USER::PaymentsReports TO WebApp;
```

### What restricted people can use

A query is refused unless it says which instances it is for and they can all be seen. If the web app can't tell, it refuses. This applies to custom reports too: one that doesn't take `@InstanceIDs` or `@InstanceID` won't run for them. A report that takes those parameters but ignores them would still show other instances, so check custom reports before giving restricted people access to them.

This only covers the web app. Someone who can also connect to the repository with the Windows app or a query tool sees whatever their own login can.

### Limits for each person

At most six of a person's queries run at once, and one of their charts, plans or deadlocks is drawn at a time, whatever they have open. The rest wait their turn, which leaves room for everyone else. A query plan can have up to 500 operators inside one another. Any more is refused, and can still be downloaded.

### OpenID Connect

```json
"Authentication": {
  "Mode": "OpenIdConnect",
  "OpenIdConnect": {
    "Authority": "https://login.microsoftonline.com/<tenant ID>/v2.0",
    "ClientId": "<application ID>",
    "ClientSecret": "dpapi:..."
  }
}
```

Register `https://<your address>/signin-oidc` as the redirect address. In Entra, app roles work better than groups, because Entra leaves the groups out for people who are in a lot of them.

`GroupClaims` (`groups` and `roles` by default) and `UserNameClaim` (`preferred_username`) can be set if your provider uses other names.

`ExtraScopes` has scopes to ask for as well as `openid` and `profile`, separated by spaces. Some providers, such as Okta, only send groups when asked for the `groups` scope. Others, such as Entra, refuse a sign-in that asks for a scope they don't know, so leave it blank unless yours needs it.

`CaseSensitive` can be `true` if your provider can have two groups or users whose names only differ by case, so that one doesn't get the other's access. The names in access profiles and in `Access:Administrators` then have to match the provider's exactly. It is `false` by default.

The web app keeps who has signed in, and their groups, in memory. When it restarts, people sign in again, usually without being asked for anything. With several web servers, have the load balancer keep each person on the same one.

#### Okta

1. In the Okta Admin Console, create an app integration with OIDC as the sign-in method and Web Application as the type.
2. Set the sign-in redirect URI to `https://<your address>/signin-oidc`, and assign the groups that can sign in.
3. On the app's Sign On tab, find Token claims and choose Show legacy configuration. Under Group Claims, edit it: set the type to Filter, the claim name to `groups`, and the filter to Matches regex `DBADash-.*`. This sends only the groups whose names start with `DBADash-`. Okta doesn't let the newer Add expression have a claim called `groups`. On older screens, the filter is under OpenID Connect ID Token.
4. In setup, choose OpenID Connect. Enter `https://<your org>.okta.com` as the authority, the app's client ID and secret, and `groups` in Extra scopes.
5. Add an administrator group by its name in Okta, such as `DBADash-Admins`.

In the settings file, that is:

```json
"OpenIdConnect": {
  "Authority": "https://<your org>.okta.com",
  "ClientId": "<client ID>",
  "ClientSecret": "dpapi:...",
  "ExtraScopes": "groups"
}
```

Then add access profiles for your other groups on the Access page, by their names in Okta. Renaming a group in Okta means changing it here too.

With a custom authorization server, the authority is its issuer address, such as `https://<your org>.okta.com/oauth2/default`. Add the `groups` claim to that server instead, under Security > API > Claims, in the ID token and always included. Leave Extra scopes blank, unless you limit the claim to a scope.

If someone sees "Sign-in refused", Okta didn't let them in: check that they, or one of their groups, are assigned to the app integration.

If someone can sign in but has no access when a group should give it, look in the web app's log. It says which groups were in the sign-in, or that there were none. With none, check that they are in the group, and that the claim's filter includes it. Otherwise, check that its name is the same in the access profile.

### Behind a reverse proxy

Set `Address` to the address people open, and `ReverseProxy:KnownProxies` to the proxy's IP addresses. Have the proxy send `X-Forwarded-Proto` and the original `Host`. If it connects to the web app over HTTP, add an endpoint for it, such as `"Kestrel": { "Endpoints": { "Http": { "Url": "http://*:5080" } } }`. HTTP is refused from anywhere else, and from the proxy when the person isn't using HTTPS. Use OpenID Connect: Windows sign-in isn't allowed behind a proxy, as it signs in a connection that the proxy could share between people.
