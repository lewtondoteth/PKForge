# Pokémon Gaff Android preview

Open the native vault with a Pokémon Gaff account. Pick a box, refresh it from the server, and tap a Pokémon for its form, origin, nature, ability, types, moves and stats when available. Open the Gaff website for Adventures, transfers, Rewards, Secret Gifts and the Randomizer. The website uses its own browser session.

The preview uses package ID `app.pokemongaff.preview` and installs alongside both PKForge and the existing Gaff Android app. Sign-in cookies and vault data stay in memory. Only the last successful server origin is remembered. The app requires HTTPS, validates hostnames and certificates, and refuses API redirects.

## Build and test

Use .NET 10, the `maui-android` workload, Android SDK Platform 36 and Java 21.

```sh
dotnet workload install maui-android
dotnet test tests/PKForge.Gaff.Tests/PKForge.Gaff.Tests.csproj
dotnet build src/PKForge.Gaff/PKForge.Gaff.csproj -f net10.0-android
```

For a LAN server, set the default origin and embed the server's **public CA certificate**. The app applies that CA only to the configured HTTPS origin.

```sh
dotnet build src/PKForge.Gaff/PKForge.Gaff.csproj -f net10.0-android \
  -p:GaffOrigin=https://10.0.0.21:4173 \
  -p:GaffCa="$HOME/.config/pokemon-gaff-preview/ca.crt"
```

The signed debug APK is in `src/PKForge.Gaff/bin/Debug/net10.0-android/`. The Android browser needs its own trust configuration for a private CA.

## Upstream and licensing

This preview is developed in the PKForge fork, based on upstream revision `c1d12b6d1b0239e57ead0c1e1add1432d24f7e3a`. The existing PKForge project remains buildable independently. Preserve upstream history, the repository GPLv3-or-later license, and applicable notices when merging upstream or distributing builds. This project includes no PKForge artwork. Review the upstream credits and the individual game art, sprite, font and UI attribution files before incorporating assets into the Gaff APK.

The [Gaff Android guide](https://github.com/lewtondoteth/pokemongaff/blob/main/android/README.md) describes the existing production client.
