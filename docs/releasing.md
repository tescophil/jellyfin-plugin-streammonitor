# Releasing

Merging a pull request into `main` that adds `release-notes/vX.Y.Z.md` releases that version: the Release workflow
builds `stream-monitor_X.Y.Z.12.zip` (Jellyfin 12) and `stream-monitor_X.Y.Z.11.zip` (Jellyfin 10.11), creates tag `vX.Y.Z` with a
GitHub release carrying both zips and the notes, and adds both builds to `manifest.json` on `main`. Pushing a tag
`vX.Y.Z` by hand does the same. A version is only ever released once.

The Test build workflow builds a zip (version `X.Y.Z.1`) for any push to `main` that changes the plugin source, and
can be run by hand, without releasing anything.
