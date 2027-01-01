# Import from X-Files

X-Files exposes a foreground UWP protocol for apps such as X-Amp to import
network locations, optional saved passwords, and selected media preferences.
The [Windows launch-for-results API](https://learn.microsoft.com/windows/uwp/launch-resume/how-to-launch-an-app-for-results)
returns the data directly to the calling app. There is no shared file or service.

## Setup on Xbox

1. In X-Amp, show the value of `Windows.ApplicationModel.Package.Current.Id.FamilyName`
   for the actual installed build. It includes the publisher suffix.
2. In X-Files, open **Menu → Settings → App import access** and enter that value.
   The setting is local to this X-Files installation, independent of the drive
   profile. To revoke access, save an empty field.
3. Keep the X-Files browser free of other dialogs or fullscreen media when
   invoking import. X-Files compares the actual
   [caller package family supplied by Windows](https://learn.microsoft.com/uwp/api/windows.applicationmodel.activation.protocolforresultsactivatedeventargs.callerpackagefamilyname)
   to the one configured. Each request shows a confirmation in X-Files, with
   **X: Share** and **B: Cancel** on the controller. A request times out after one minute.

## Version 1

From X-Amp's UI thread, call `LaunchUriForResultsAsync` using
`xfiles-import://export/v1` and the installed X-Files package family name as the
target. Use the actual installed family name for that distribution (for example
`XFiles.Xbox_jgz7qwhvc5jpc` for the current Dev Mode package).

```csharp
using System;
using Windows.Foundation.Collections;
using Windows.System;

// From an async UI handler:
var input = new ValueSet { ["scope"] = "network-locations" };
var options = new LauncherOptions { TargetApplicationPackageFamilyName = xFilesPackageFamilyName };
var result = await Launcher.LaunchUriForResultsAsync(
    new Uri("xfiles-import://export/v1"), options, input);

if (result.Status == LaunchUriStatus.Success && result.Result != null &&
    result.Result.TryGetValue("version", out var version) && version is int major && major == 1 &&
    result.Result.TryGetValue("status", out var status) && (status as string) == "ok" &&
    result.Result.TryGetValue("payload", out var payload) && payload is string json)
{
    // Parse the JSON for the requested scope. Do not write it to logs.
}
```

| `scope` string | `payload` JSON on success |
|---|---|
| `network-locations` | `{ "locations": [...] }`, without passwords |
| `network-locations-with-passwords` | Same shape, with `password` included only for locations with a stored password |
| `media-preferences` | `{ "mediaVolume": 75, "lastVisualizer": "Default" }`, using the active profile's values |

Each network location has `id` (positive integer), `protocol` (`smb`, `ftp`, `ftps`, `sftp`, or `webdav`),
`name`, `host`, `port` (integer, `0` for default), `username`, and `share`
(SMB share or remote starting folder). Optional string values are represented by
empty strings. A missing `password` means the importer may need to prompt for it.
Save any received password directly in X-Amp's own Credential Locker under
its imported location's identity. Reuse an existing connection if its identity
matches, and do not overwrite a saved password with an absent field. Validate
locations and ask for approval in X-Amp if importing would replace existing settings.

Network scopes return at most five locations in ascending `id` order. If JSON
includes `nextAfterId`, pass it back as the `afterId` **Int32** in a subsequent
request with the same scope. Alternatively, pass a single `locationId` **Int32**
when the user selects a specific location. Do not send both fields. IDs are local
to the active profile; use the connection fields for deduplication in X-Amp.

Non-success results omit `payload` and return `status` as `unauthorized`,
`invalid-request`, `unsupported-version`, `busy`, `cancelled`, `not-found`,
`too-large`, or `error`. Separately handle Windows launcher failures such as
`AppUnavailable`. For `too-large`, request a single location or report that the
location exceeds the transport limit. The export never returns Device Portal
credentials, SFTP host trust, logs, or arbitrary settings keys.
