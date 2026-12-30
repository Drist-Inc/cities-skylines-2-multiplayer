const fs = require("node:fs");
const path = require("node:path");

const [version, mode, ...extra] = process.argv.slice(2);
if (!/^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/.test(version) ||
    version.split(".").some(part => Number(part) > 65534) ||
    (mode !== undefined && mode !== "--set") || extra.length) {
    throw new Error("Usage: node scripts/check-release-version.cjs X.Y.Z [--set]");
}

// Check every input before writing. Keep explicit project versions readable by
// the game toolchain, the release workflow and standalone updater builds.
const changes = new Map();
function field(file, pattern, expected = version) {
    const name = path.resolve(__dirname, "..", file);
    const source = changes.get(name) ?? fs.readFileSync(name, "utf8");
    const matches = [...source.matchAll(pattern)];
    if (matches.length !== 1) throw new Error(file + ": expected one version field for " + pattern);
    const actual = matches[0][0];
    if (actual === expected) return;
    if (mode !== "--set") throw new Error(file + " has version " + actual + ", expected " + expected);
    changes.set(name, source.replace(pattern, expected));
}

for (const project of ["CS2M", "CS2M.Updater", "CS2M.API", "CS2M.BaseGame"]) {
    field(project + "/" + project + ".csproj", /(?<=<Version>)[^<]+(?=<\/Version>)/g);
}
field("CS2M/CS2M.csproj", /(?<=<AssemblyVersion>)[^<]+(?=<\/AssemblyVersion>)/g, version + ".0");
field("CS2M.UI/mod.json", /(?<="version": ")[^"]+/g);
field("CS2M/Properties/PublishConfiguration.xml", /(?<=<ModVersion Value=")[^"]+/g);
field("scripts/package-release.ps1", /(?<=\[string\]\$Version = ")[^"]+/g);
field("scripts/package-release.sh", /(?<=VERSION="\$\{1:-)[^}]+/g);

for (const file of ["README.md", "docs/construction-sync.ru.md"]) {
    field(file, /(?<=^# CS2M (?:\/ Cities: Skylines II Multiplayer )?)\d+\.\d+\.\d+/gm);
    field(file, /(?<=^\*\*.*? CS2M )\d+\.\d+\.\d+/gm);
    field(file, /(?<=CS2M-)\d+\.\d+\.\d+(?=-win-x64\.zip)/g);
}
field("README.md", /(?<=Operations implemented in )\d+\.\d+\.\d+/g);
field("README.md", /(?<=package-release\.ps1 -Configuration Release -Version )\d+\.\d+\.\d+/g);
field("README.md", /(?<=package-release\.sh )\d+\.\d+\.\d+/g);

for (const [file, text] of changes) fs.writeFileSync(file, text);
