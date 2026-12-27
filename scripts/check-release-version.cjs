const fs = require("node:fs");
const path = require("node:path");

const version = process.argv[2];
if (!/^\d+\.\d+\.\d+$/.test(version)) throw new Error("Expected a numeric major.minor.patch version");
function check(file, actual, expected = version) {
    if (actual !== expected) throw new Error(`${file} has version ${actual}, expected ${expected}`);
}

check("CS2M.UI/mod.json", require("../CS2M.UI/mod.json").version);
for (const project of ["CS2M", "CS2M.Updater"]) {
    const file = `${project}/${project}.csproj`;
    const source = fs.readFileSync(path.resolve(__dirname, "..", file), "utf8");
    check(file, source.match(/<Version>([^<]+)<\/Version>/)?.[1]);
    if (project === "CS2M") {
        check(file, source.match(/<AssemblyVersion>([^<]+)<\/AssemblyVersion>/)?.[1], version + ".0");
    }
}
