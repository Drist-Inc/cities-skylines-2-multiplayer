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
        "cs2/ui": {Button: ({children}) => React.createElement("button", null, children)},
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

test("losing the host while the join form is hidden leaves a dismissible offline warning", () => {
    const render = fixture();
    assert.match(render({PlayerStatus: "LOADING_MAP"}, "loading"), /LOADING_MAP/);
    assert.match(render({PlayerStatus: "INACTIVE", SessionLost: true}), /role="alert".*SessionLost.*dismissView/);
    assert.equal(render({SessionLost: false}), "game");
    assert.doesNotMatch(render({PlayerStatus: "DIRECT_CONNECT", SessionLost: true}), /SessionLost/);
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

test("full resync shows host wait, reused bytes, network payload and remaining snapshot data separately", () => {
    const render = fixture();
    const mib = 1024 * 1024;
    const details = phase => ({phase, host: 1200, cache: 500, network: 1700, map: 4400, simulation: 600,
        cachedBytes: 4 * mib, payloadBytes: 0.5 * mib, verifiedRate: 2 * mib,
        editsDone: 0, editsTotal: 0});
    const wait = render({PlayerStatus: "PLAYING", ResyncWaitSeconds: 25,
        DownloadStage: "prepare", TransferDetails: details("Host")});
    assert.match(wait, /Transfer.prepare.*timeHost.*1.2/);
    assert.doesNotMatch(wait, /timeCache|MiB/);
    const cache = render({PlayerStatus: "DOWNLOADING_MAP", ResyncWaitSeconds: 0,
        DownloadStage: "cache", TransferDetails: details("Cache")});
    assert.match(cache, /timeHost.*timeCache.*0.5/);
    assert.doesNotMatch(cache, /MiB|timeNetwork/);
    const transfer = render({DownloadStage: "", DownloadDone: 6 * mib, DownloadRemaining: 2 * mib, DownloadSpeed: mib / 2,
        TransferDetails: details("Network")});
    assert.match(transfer, /75%.*0.5 MiB\/s.*0:01.*remaining.*2.0 MiB.*timeCache.*4.0 MiB.*timeNetwork.*0.5 MiB.*1.7/);
    const loading = render({PlayerStatus: "LOADING_MAP", TransferDetails: details("Map")});
    assert.match(loading, /timeMap.*4.4/);
    assert.doesNotMatch(loading, /remaining|timeSimulation/);
    const starting = render({PlayerStatus: "PLAYING", TransferDetails: details("Simulation")});
    assert.match(starting, /timeSimulation.*0.6/);
    assert.doesNotMatch(starting, /progressbar|NaN|%/);
    const replay = render({TransferDetails: {...details("Simulation"), editsDone: 17, editsTotal: 20}});
    assert.match(replay, /Transfer.sync.*17 \/ 20.*85%.*progressbar/);
    const complete = render({TransferDetails: details("Summary")});
    assert.match(complete, /Transfer.ready.*timeHost.*timeSimulation.*0.6/);
    assert.doesNotMatch(complete, /remaining|progressbar/);
    assert.doesNotMatch(render({ResyncWaitSeconds: 20, DownloadStage: "repair"}), /timeHost|MiB|Transfer.ready/);
    assert.equal(render({TransferDetails: details("Idle"), ResyncWaitSeconds: 0}), "game");
});
