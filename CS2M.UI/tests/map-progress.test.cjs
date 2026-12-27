// node --test CS2M.UI/tests/map-progress.test.cjs
const assert = require("node:assert/strict");
const test = require("node:test");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const ts = require("typescript");
const React = require("react");
const {renderToStaticMarkup} = require("react-dom/server");

const source = file => fs.readFileSync(path.join(__dirname, "../src", file), "utf8");
const {outputText} = ts.transpileModule(source("screens/map-progress.tsx"), {compilerOptions: {
    jsx: ts.JsxEmit.ReactJSX, module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2020
}});

function fixture() {
    const state = {JoinMenuVisible: false, ChatVisible: false};
    const modules = {
        "react/jsx-runtime": require("react/jsx-runtime"),
        "../../mod.json": {default: {id: "CS2M"}},
        "./join-game-menu": {playerStatus: "PlayerStatus"},
        "./map-progress.module.scss": {default: {}},
        "cs2/api": {
            bindValue: (_, name, initial) => { state[name] = initial; return name; },
            useValue: name => state[name]
        },
        "cs2/l10n": {
            LocalizedString: ({id}) => id, LocalizedNumber: ({value}) => value.toFixed(1), Unit: {FloatSingleFraction: 0}
        }
    };
    const exports = {};
    vm.runInNewContext(outputText, {exports, require: name => modules[name]});
    const Overlay = exports.MapProgressOverlay(({screen}) => screen);
    return (update, screen = "game") => {
        Object.assign(state, update);
        return renderToStaticMarkup(React.createElement(Overlay, {screen}));
    };
}

test("one overlay survives closing the join menu and switching to the loading screen", () => {
    assert.match(source("index.tsx"), /extend\('game-ui\/overlay\/overlay-ui.tsx', 'OverlayUI', MapProgressOverlay\)/);
    for (const screen of ["chat", "join-game-menu"]) {
        assert.doesNotMatch(source("screens/" + screen + ".tsx"), /DownloadDone|MapProgressOverlay|progressbar/);
    }
    const render = fixture();
    assert.match(render({PlayerStatus: "DIRECT_CONNECT", JoinMenuVisible: true}, "menu"), /menu.*DIRECT_CONNECT/);
    assert.match(render({PlayerStatus: "WAITING_TO_JOIN", JoinMenuVisible: false}), /Resync.Waiting/);
    assert.match(render({PlayerStatus: "DOWNLOADING_MAP", DownloadStage: "prepare"}), /Transfer.prepare/);
    const mib = 1024 * 1024;
    const cached = render({DownloadStage: "cache", DownloadDone: 2 * mib, DownloadRemaining: 6 * mib});
    assert.match(cached, /Transfer.cache/);
    assert.doesNotMatch(cached, /progressbar|MiB|%/);
    const tcp = render({DownloadStage: "", DownloadSpeed: mib, DownloadTransport: "TCP"});
    assert.equal(tcp.match(/role="progressbar"/g).length, 1);
    assert.match(tcp, /25%.*2.0 \/ 8.0 MiB.*TCP.*1.0 MiB\/s.*0:06/);
    const udp = render({DownloadTransport: "UDP", DownloadSpeed: 0});
    assert.match(udp, /25%.*UDP/);
    assert.doesNotMatch(udp, /MiB\/s|TCP|0:06/);
    const loading = render({PlayerStatus: "LOADING_MAP"}, "loading");
    assert.match(loading, /loading.*LOADING_MAP/);
    assert.doesNotMatch(loading, /UDP|MiB|progressbar|%/);
    assert.equal(render({PlayerStatus: "PLAYING"}), "game");
});

test("repair progress never leaks into fallback, success or the next download", () => {
    const render = fixture();
    const wait = render({PlayerStatus: "PLAYING", ResyncWaitSeconds: 30, DownloadStage: "repair"});
    assert.match(wait, /Transfer.repair/);
    assert.doesNotMatch(wait, /%|progressbar/);
    assert.match(render({RepairDone: 1, RepairTotal: 4}), /1 \/ 4.*25%/);
    for (const stage of ["verified", "fallback"]) {
        const notice = render({DownloadStage: stage});
        assert.match(notice, new RegExp("Transfer." + stage));
        assert.doesNotMatch(notice, /%|progressbar/);
    }
    assert.match(render({DownloadStage: ""}), /Transfer.prepare/);
    assert.doesNotMatch(render({PlayerStatus: "DOWNLOADING_MAP"}), /%|MiB|progressbar/);
    assert.equal(render({PlayerStatus: "INACTIVE"}), "game");
    assert.equal(render({PlayerStatus: "PLAYING", ResyncWaitSeconds: 0, DownloadStage: "repair"}), "game");
});
