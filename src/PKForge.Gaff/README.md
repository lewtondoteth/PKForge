# Pokémon Gaff Android preview

Open the native Vault with a Pokémon Gaff account. Boxes retain their actual slot positions and capacity. Tap a Pokémon for its form, origin, nature, ability, types, moves and stats. The client loads the exact form and shiny PNG from the authenticated Gaff artwork endpoint. Missing artwork and offline boxes use named slots. The Gaff logo is copied unchanged from `web/public/pokemon-gaff-logo.webp` in the Pokémon Gaff repository.

Choose a Vault Pokémon to invite it into Poképark, assign it as your partner, or start a Pokéwalker course. Poképark has a Living Poképark view, resident care, brushing and racing, and the server journal and bonds. **Open full Poképark** opens the full map and its other activities in the browser. Pokéwalker supports clock-based strolls, the phone step counter when available, Radar, Dowsing and homecoming. The Android launcher lists five **Gaff Native** widgets. Pick a Vault Egg to follow its progress in the Egg widget. Open the Gaff website for Adventures, Rewards, Secret Gifts and Randomizer. Your browser uses its own sign-in.

The preview uses package ID `app.pokemongaff.preview` and installs alongside both PKForge and the existing Gaff Android app. The app requires HTTPS, validates hostnames and certificates, and refuses API redirects. Enable **Keep me signed in on this device** to reopen the last synced Vault and previously viewed companion summaries offline. Android secure storage holds the renewable session ticket and the key for the encrypted snapshot. The app binds the snapshot to the server origin and account, clears it on sign-out or session rejection, and requires a successful refresh before offline users can resume transfers or companion actions.

Game save access is paused in Android releases. Existing recovery files stay on the device.

### Transfer recovery

The document provider must grant durable read and write permission. Close the
game before applying changes. The app saves its account- and origin-bound
journal and exact original before submitting a batch. It downloads the staged
patch, checks the current file against the original, reads the write back and
confirms it over HTTPS. If the response is interrupted, open **Transfer save**
again with the same account and server. If a document provider leaves a partial
write, use **Export pending backup** and restore the original before retrying.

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

This preview is developed in the PKForge fork, based on upstream revision `c1d12b6d1b0239e57ead0c1e1add1432d24f7e3a`. The existing PKForge project remains buildable independently. Preserve upstream history, the repository GPLv3-or-later license, and applicable notices when merging upstream or distributing builds. The launcher previews are linked from the original PKForge Android artwork. The server renders widget and Living Poképark pictures from the pinned PKForge assets and credited PMDCollab animation sheets. See the upstream notices and the [PMDCollab artist credits](https://sprites.pmdcollab.org/).

The [Gaff Android guide](https://github.com/lewtondoteth/pokemongaff/blob/main/android/README.md) describes the existing production client.
