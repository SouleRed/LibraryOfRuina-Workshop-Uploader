# Steamworks dependencies

These binaries are committed so application builds do not download `Facepunch.Steamworks` dynamically.

- Upstream package: `Facepunch.Steamworks` 2.3.3
- Managed target: .NET Framework 4.6 (`lib/net46`), compatible with this project's .NET Framework 4.8 target
- `Facepunch.Steamworks.Win64.dll` SHA-256: `571783B430D20C984F0FEA5E09B0547DB169AB15D70671E0546E7A43AAC48168`
- `steam_api64.dll` SHA-256: `473F5A312B56519F347741B63F3DEA590946B96EA40EF3803D5F452C39AF2F1E`

Local patch to the managed DLL: Query.ApplyReturns(handle) calls SteamUGC.Internal.SetLanguage(handle, language) when language is set. Upstream 2.3.3 stores Query.InLanguage in a field but never applies it to the native handle. The native DLL is unchanged.

Facepunch.Steamworks is distributed under the MIT license; see `LICENSE.Facepunch.Steamworks.txt`.
