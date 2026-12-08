# UDK Object Generator (source)

Unmodified source of the UDK Object Generator, a tool that reads a Rocket League map package and writes a T3D
of its actors to paste into UDK.

- `app/` = the app, from the `udkobjectgenerator` branch at commit 96b5bc3 (matches the DLL shipped with the
  prebuilt release).
- `RLUPKT.Core/` = the RLUPKT decryption library it uses (Martinii89/RLUPKT, MIT).

Fixes for current Rocket League packages (licensee 34) and extra map features live on the `patches-2026-11`
branch. This `main` branch stays as the original so `git diff main patches-2026-11` shows every change.
