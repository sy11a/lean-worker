# opencode 2 plugin folders

Each subfolder `<name>/` here is the source of one local plugin folder of the opencode 2 runtime (spec V3): a
`package.json` whose `main` names the entry file, and that file. The launcher embeds every file below a subfolder at
build time (`LeanWorker.csproj`) and never reads this folder at run time. `LeanWorker opencode2 install <version>`
copies the folders that the version's entry in `opencode-versions.json` pins to `<v2 home>/plugins/<name>/`,
checks each against its listed `sha256-` folder hash and lists it in the v2 home's global config. A launch checks the
hash again before every v2 run.

No plugin lives here yet: the plugin folders land here in P3-05 and P3-11 (`lean-worker-guard` first). Change a plugin only in
the same pull request that updates its hash in `opencode-versions.json`.

This README is not a plugin and is not embedded.
