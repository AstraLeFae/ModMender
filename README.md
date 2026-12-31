# Mod Mender

A Dalamud plugin prototype that finds Penumbra mods with gear and weapon materials from before Dawntrail, converts them in place, and can undo that.

## What it does

* Finds `character.shpk` materials with the old 16 row color table, and `characterlegacy.shpk` materials without an index texture.
* Converts the color and dye tables to 32 rows, switches the shader to `characterlegacy.shpk` and updates the shader constants.
* Creates the missing index (`_id`) texture from the alpha channel of the normal map (BC1, BC3, BC7 and BGRA8), for each option of the mod that has its own normal map.
* Moves old glass (`characterglass.shpk`) to the current version of its shader, using the settings of a glass material of the game. Glass with a mask of its own is only reported.
* Updates texture paths that the game renamed (`_n` to `_norm`, `_d` to `_base`, and `_m` to `_mask` for the new shaders), if the mod does not contain the texture itself. The new masks do not work with `characterlegacy.shpk`, so this case is only reported.
* Backs up each changed file and restores it byte for byte. Files that changed after the fix are never overwritten.

Old hair and skin materials are reported, but not converted yet. Mods can contain an old copy of the shared animation pack (`resident/action.pap`) that lacks animations the game added later. The missing ones are copied from the game files, and the existing bytes of the mod's animation data are kept, except for the lists in the container. The result is read again and compared before it is written. Packs that lack at least half are not reported, because the author most likely left them out on purpose.

Mods that are disabled for the player's collection are marked, and can be hidden. `Fix all` only touches the materials of the mods that are shown. Animations are fixed one mod at a time.

## Integration with Penumbra

Only the public IPC is used: a line in the panel of each affected mod (`PostEnabledDraw`), a settings section (`RegisterSettingsSection`), `ReloadMod` and `RedrawObject`. `/modmender` opens the full list.

## Layout

* `Core` has no dependency on Dalamud or Penumbra, so it can be tested alone or be moved elsewhere.
* `Plugin` holds the UI and the calls to Penumbra.
* `Tests` works on copies of real mods. It never changes the originals.

`build-plugin.sh` and `build-tests.sh` use the compiler of the Visual Studio Build Tools. `ModMender.csproj` is meant for a normal build with the .NET 10 SDK, but has not been tried yet.

## Known limits

* The fixes for glass and renamed textures were only tested on materials made from the game's own files, because no mod with these problems was at hand.
* File swaps to renamed textures are not checked.
* Index values between two row pairs are clamped to the closer row, because the new format can not blend them.
* A converted mod that an author updates later is simply scanned again. Its old backup will then refuse to restore.

## Status

This is a prototype. Material and animation fixes were tested on copies of real mods, and a few of them in the game. The code and the documentation were written by an AI assistant (Claude). The idea, the direction and the tests in the game came from a player who is not a programmer.

The `main` branch only repairs materials. The `animations` branch also completes old copies of the shared animation pack.

## License

AGPL-3.0, the same as Penumbra. See `LICENSE`.
