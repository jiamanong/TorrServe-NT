# Third-party notices

TorrServe NT is a Windows client that uses or interoperates with the following third-party components and services. TorrServe NT itself is released under the MIT License (see `LICENSE`); the components and services below remain under their own terms.

## Runtime and NuGet packages

| Component | Version | License / terms | Used by |
| --- | --- | --- | --- |
| Microsoft.WindowsAppSDK | 2.6.5 | Microsoft Software License Terms for Microsoft Windows App SDK (`license.txt` in the NuGet package) | TorrServe.Windows |
| Microsoft.Windows.SDK.BuildTools | 10.0.26100.4654 | Microsoft license terms (`https://aka.ms/WinSDKLicenseURL`) | TorrServe.Windows |
| Microsoft.Extensions.DependencyInjection | 10.0.16 | MIT (`https://licenses.nuget.org/MIT`) | TorrServe.Windows |
| Microsoft.Extensions.Http | 10.0.16 | MIT (`https://licenses.nuget.org/MIT`) | TorrServe.Windows |
| System.Security.Cryptography.ProtectedData | 10.0.16 | MIT (`https://licenses.nuget.org/MIT`) | TorrServe.Windows |
| HtmlAgilityPack | 1.13.1 | MIT (`https://licenses.nuget.org/MIT`) | TorrServe.Core |
| Microsoft.NET.Test.Sdk | 17.11.1 | MIT (`https://licenses.nuget.org/MIT`) | TorrServe.Tests |
| xunit | 2.9.2 | Apache-2.0 (`https://licenses.nuget.org/Apache-2.0`) | TorrServe.Tests |
| xunit.runner.visualstudio | 2.8.2 | Apache-2.0 (`https://licenses.nuget.org/Apache-2.0`) | TorrServe.Tests |

The .NET 10 runtime and Windows App Runtime 2.6.5 are separate prerequisites installed by the user and are not redistributed in the application ZIP. See:

- .NET license information: `https://github.com/dotnet/runtime/blob/main/LICENSE.TXT`
- Microsoft Windows App SDK license terms: `https://learn.microsoft.com/windows/apps/windows-app-sdk/`

## TorrServer

TorrServer is a separate project by YouROK:

- Project: `https://github.com/YouROK/TorrServer`
- License: GNU General Public License v3.0 (GPL-3.0)
- Distribution: TorrServer is **not bundled** with TorrServe NT. The app launches a user-selected TorrServer executable and can download Windows amd64 release assets from the official `YouROK/TorrServer` GitHub Releases when the user chooses to install or update it.
- TorrServe NT communicates with TorrServer over its HTTP API and does not include TorrServer source code or binaries in its repository or release archive.

If a release or package is changed to bundle TorrServer, the GPL-3.0 obligations must be reviewed and satisfied separately.

## TorrentSearch provider mappings

The built-in torrent search response mappings (Knaben, TorrentsCSV, Rutor, Nyaa, YTS) and magnet construction approach are adapted from TorrentSearch:

- Project: `https://github.com/prajwalch/TorrentSearch`
- Copyright (c) 2026 Prajwal Chapagain
- License: MIT
- Reference revision: `790055d545276b3bc137dc27ebaa40ed24bc5107`
- The Android application itself is not bundled.

```
MIT License

Copyright (c) 2026 Prajwal Chapagain

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Services and external applications

TorrServe NT can connect to or launch the following independent services and applications. They are not bundled and are governed by their own terms and licenses:

- Metadata: TMDB, OMDb, Kinopoisk, AniList
- Search sources: Knaben, TorrentsCSV, Rutor, Nyaa, YTS, and optional Jackett (`https://github.com/Jackett/Jackett`)
- Media players: MPC-BE, MPC-HC, VLC, PotPlayer, SMPlayer, and any user-selected `.exe`; Windows default handler
- Icons and images: application assets in `windows/TorrServe.Windows/Assets/` are part of this project's UI assets, covered by the project's MIT License. No upstream TorrServe-Silicon assets were copied.
- Documentation screenshots in `docs/screenshots/` were captured from the Beta 1 candidate application and show sample data only.
