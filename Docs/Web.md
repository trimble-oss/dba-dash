# DBA Dash on the web (preview)

A web version of DBA Dash with the same tree, tabs and date range as the Windows app. **So far it only has the frame: the tabs don't show data yet.** It isn't included in releases.

It only reads the repository. It never connects to the monitored instances, and can't send them messages.

## How access works

Three things decide what someone can do:

| | Set by | |
|---|---|---|
| Who they are | Windows, or your identity provider through OpenID Connect (Microsoft Entra ID, Okta, Keycloak...) | The web app never sees or stores a password |
| What they can do | The database user in their access profile, and its database roles | SQL Server applies it: each query runs as that user |
| Which instances they see | The instances or tags in their access profile | The web app applies it, to every query |

Someone who signs in but matches no access profile has no access.

## Set up the repository

Create a database user for each level of access. They have no login, so they can't be used to connect:

```sql
CREATE USER DBADashWebRead WITHOUT LOGIN;
ALTER ROLE AppReadOnly ADD MEMBER DBADashWebRead;
```

Create a user for the account the web app runs as, and let it act as those users. It needs nothing else. Don't add it to any role:

```sql
CREATE LOGIN [DOMAIN\DBADashWeb$] FROM WINDOWS;
CREATE USER [DOMAIN\DBADashWeb$] FOR LOGIN [DOMAIN\DBADashWeb$];
GRANT IMPERSONATE ON USER::DBADashWebRead TO [DOMAIN\DBADashWeb$];
```

When it starts, the web app logs a warning if its login is in `sysadmin`, or if one of the users is in `db_owner`.

## Settings

Put settings in `appsettings.local.json`, next to `DBADashWeb.exe`. Restart the app after a change. It won't start if the access settings are incomplete.

```json
{
  "AllowedHosts": "dbadash.example.com",
  "Kestrel": {
    "Endpoints": {
      "Https": {
        "Url": "https://*:443",
        "Certificate": { "Subject": "dbadash.example.com", "Store": "My", "Location": "LocalMachine" }
      }
    }
  },
  "ConnectionStrings": {
    "Repository": "Server=REPOSITORY1;Database=DBADashDB;Integrated Security=true"
  },
  "Authentication": { "Mode": "Windows" },
  "Access": {
    "Profiles": [
      { "Name": "DBAs", "Groups": [ "DOMAIN\\DBA Team" ], "DatabaseUser": "DBADashWebRead", "AllInstances": true },
      {
        "Name": "Payments team",
        "Groups": [ "DOMAIN\\Payments" ],
        "DatabaseUser": "DBADashWebRead",
        "TagScopes": [ [ "Team:Payments", "Environment:Production" ] ],
        "Instances": [ "SQLTEST01" ]
      }
    ]
  }
}
```

Settings can also be environment variables starting `DBADASHWEB_`, with `__` between the levels, such as `DBADASHWEB_ConnectionStrings__Repository`. To keep a secret out of the file, run `DBADashWeb.exe --encrypt` on the web server, enter the value, and use the `dpapi:...` text it gives you as the setting. It only works on that computer, but any account that can sign in to it could decrypt it, so limit who can read the file as well.

### Access profiles

- **Groups** and **Users** say who the profile is for. With Windows, groups are `DOMAIN\Group` or a SID. With OpenID Connect they are the values in the group claims, which for Entra are group object IDs or app role names.
- **AllInstances** gives every instance, including ones added later. Otherwise use **Instances**, **TagScopes** or both.
- **Instances** are connection names or server names. Display names don't work here, as they can be changed in the Windows app. An Azure SQL server's name covers all of its databases.
- **TagScopes** is a list of lists of `Name:Value` tags. Within one list, tags with different names must all match and tags with the same name are alternatives, as for alert rules. An instance needs to match one of the lists. A tag that doesn't exist matches nothing.
- If someone matches more than one profile, the first decides their database user. Other matching profiles with the same database user add their instances. Ones with a different database user are ignored, so list the profile with the most access first.

**If you restrict by tag, anyone who can edit tags in the Windows app can change what those people see.** List the instances if that matters.

Changes to tags take up to a minute. Changes to someone's groups apply when they next sign in, which is at most `Authentication:SessionHours` (8 by default) later. To remove someone straight away, restart the web app; with OpenID Connect, also remove their group or user from the profiles, as their sign-in cookie lasts as long as the session.

### What restricted people can use

A query is refused unless it says which instances it is for and they can all be seen. If the web app can't tell, it refuses. This will apply to custom reports too: one that doesn't take `@InstanceIDs` or `@InstanceID` won't be available to them. A report that takes those parameters but ignores them would still show other instances, so check custom reports before giving restricted people access to them.

This only covers the web app. Someone who can also connect to the repository with the Windows app or a query tool sees whatever their own login can.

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

### Behind a reverse proxy

Set `ReverseProxy:KnownProxies` to the proxy's IP addresses, and have it send `X-Forwarded-Proto` and the original `Host`. Use OpenID Connect: Windows sign-in isn't allowed behind a proxy, as it signs in a connection that the proxy could share between people.
