# Yuris Echo Theme (prototype overlay)

Theme overlay for the Yuri's Echo fork of the CnCNet client. The full theme
is based on the stock Yuri Theme shipped with CnCNet Yuri's Revenge; this
folder only carries the files that differ.

## Install

1. Copy the game's stock `Resources\Yuri Theme\` folder to
   `Resources\Yuris Echo Theme\`.
2. Copy `MainMenu\mainmenubg.png` from this folder over the same path in the
   new theme folder (stock Yuri artwork with a slight saturation/contrast
   grade, kept vivid at the native 800x600 size). All other textures are the
   stock Yuri Theme ones, copied unchanged in step 1.
3. Register the theme in `Resources\ClientDefinitions.ini`:

   ```ini
   [Themes]
   3=Yuris Echo Theme,Yuris Echo Theme\
   ```

4. In the client: Options -> Theme -> Yuris Echo Theme.

   `MainMenu.ini` also sets `Visible=False` for `lblVersionLabel` so the
   "Client Version:" caption never shows next to the (removed) version link.

## Code changes in this fork

- `ClientCore/Launch/Spawner/SpawnerGameLauncher.cs`: mirrors `game.fnt`
  into `cncnet.fnt` before spawn launches (the spawner patches the font
  filename to `cncnet.fnt`; without the file Russian text renders as
  mojibake) and queues LuaAPI injection after a successful spawn start.
- `ClientCore/Launch/Spawner/LuaApiInjector.cs`: remote-LoadLibrary
  injector for `LuaAPI.dll` (no-op when the file is absent, e.g. stock
  CnCNet installs). Ported from Yuri's Echo's own injector.
- Client updates are disabled (`UserINISettings` default
  `CheckforUpdates=false`, automatic menu checks gated off, version/update
  links removed from the main menu) so the updater can never overwrite this
  local build. Deploy the net48 build (`Resources\clientdx.exe` +
  `Resources\Binaries\`); the NET8 build in `BinariesNET8\` is not what the
  launcher stub starts on this install.
