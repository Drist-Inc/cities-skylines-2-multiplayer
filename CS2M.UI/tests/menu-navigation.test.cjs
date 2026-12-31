// node --test CS2M.UI/tests/menu-navigation.test.cjs
const assert = require("node:assert/strict");
const test = require("node:test");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const ts = require("typescript");
const React = require("react");
const {renderToStaticMarkup} = require("react-dom/server");
const el = React.createElement;

// Run the actual screen components against the stock menu's five slots.
// The game sends Escape to SubScreen.onClose or the Pause Menu action.
function fixture(menu) {
    const state = {modSupport: [], PlayerStatus: "INACTIVE", JoinErrorMessage: [], SavedServers: [],
        UpdateState: "disabled", AvailableVersion: "", UpdaterMissing: false};
    const ui = {state, buttons: [], tabs: []};
    const passthrough = ({children}) => children;
    const modules = {
        "react": React,
        "react/jsx-runtime": require("react/jsx-runtime"),
        "../../mod.json": {default: require("../mod.json")},
        "cs2/api": {
            bindValue: (_, name, fallback) => {
                state[name] ??= fallback;
                return name;
            },
            useValue: name => state[name],
            trigger: (_, name, ...args) => { ui.trigger = name; ui.args = args; }
        },
        "cs2/modding": {getModule: (_, name) => ({
            SubScreen: props => {
                ui.back = props.onClose;
                ui.focus = props.focusKey;
                return el("div", null, "multiplayer", props.children);
            },
            InputActionConsumer: props => {
                ui.pause = props.actions["Pause Menu"];
                return props.children;
            },
            DetailSection: ({title, content, footer}) => el("section", null, title, content, footer),
            FooterButton: ({disabled, onSelect, children}) => {
                ui.selectFooter = disabled ? null : onSelect;
                return el("button", {disabled, onClick: onSelect}, children);
            }
        })[name] || passthrough},
        "cs2/input": {FocusBoundary: passthrough, NavigationScope: passthrough},
        "./saved-servers.module.scss": {default: {}},
        "./compatibility.module.scss": {default: {}},
        "./marker-settings.module.scss": {default: {}},
        "./host-recovery.module.scss": {default: {}},
        "cs2/ui": {Scrollable: passthrough, Button: ({disabled, onSelect, children, role, "aria-checked": checked, "aria-pressed": pressed}) => {
            if (role === "switch") {
                ui.toggle = {checked, select: disabled ? null : onSelect};
                return children;
            }
            if (pressed !== undefined) {
                ui.tabs.push({pressed, select: onSelect});
                return children;
            }
            ui.buttons.push(disabled ? null : onSelect);
            return children;
        }}, "cs2/l10n": {
            LocalizedString: ({id, args}) => id.startsWith("CS2M.UI.JoinError.") && args
                ? id + " " + Object.values(args).join(" ") : id, useLocalization: () => ({translate: id => id})
        },
        "../util/export-logs": {ExportLogs: () => "logs"},
        "../util/input-field": {InputField: ({disabled}) => disabled ? "locked" : "input"},
        "api": {}, "../api": {},
        "./marker-settings": {MarkerSettings: ({username}) => "markers:" + username},
        "./host-recovery": {HostRecovery: () => null, restoreStatus: "RestoreStatus"}
    };
    function load(file) {
        const source = fs.readFileSync(path.join(__dirname, "../src", file), "utf8");
        const {outputText} = ts.transpileModule(source, {compilerOptions: {
            jsx: ts.JsxEmit.ReactJSX, module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2020
        }});
        const exports = {};
        vm.runInNewContext(outputText, {exports, require: name => modules[name]}, {filename: file});
        return exports;
    }
    // Keep only the selected tab between static renders of the same menu.
    modules.react = {...React, useState: initial => [ui.tab ?? initial, value => { ui.tab = value; }]};
    modules["./compatibility"] = load("screens/compatibility.tsx");
    modules.react = React;
    modules["./saved-servers"] = load("screens/saved-servers.tsx");
    modules["./mod-updates"] = load("screens/mod-updates.tsx");
    modules["../screens/join-game-menu"] = load("screens/join-game-menu.tsx");
    modules["../screens/host-game-menu"] = load("screens/host-game-menu.tsx");
    ui.settings = status => {
        ui.buttons.length = 0;
        ui.toggle = null;
        state.PlayerStatus = status;
        state.Username = "Alex";
        const screen = modules["../screens/" + menu + "-game-menu"];
        return renderToStaticMarkup(el(menu === "join" ? screen.JoinGameSettings : screen.HostGameSettings));
    };
    modules["extends/main-menu"] = load("extends/main-menu.tsx");
    const {menuRoot, MenuUIExtensions} = modules["extends/main-menu"];
    ui.loadRegistrar = () => {
        modules["./screens/join-game-menu"] = modules["../screens/join-game-menu"];
        modules["./screens/host-game-menu"] = modules["../screens/host-game-menu"];
        modules["./screens/chat"] = {ChatIcon: passthrough, ResyncIcon: passthrough, ChatPanel: passthrough};
        modules["./screens/coop"] = {CoopIcon: passthrough};
        modules["./screens/map-indicators"] = {MapIndicators: passthrough};
        modules["./screens/map-progress"] = {MapProgressOverlay: passthrough};
        return load("index.tsx").default;
    };
    const Root = menuRoot(menu)(passthrough);
    const Group = MenuUIExtensions(passthrough);
    const Native = () => "native";
    ui.render = (slot, visible, scoped = true) => {
        ui.buttons.length = 0;
        ui.tabs.length = 0;
        ui.selectFooter = null;
        ui.trigger = null;
        state.JoinMenuVisible = menu === "join" && visible;
        state.HostMenuVisible = menu === "host" && visible;
        const slots = Array(5).fill(false);
        if (slot !== null) slots[slot] = el(Native, {key: slot, focusKey: slot + (menu === "host" ? 10 : 0)});
        const group = el(Group, null, slots);
        return renderToStaticMarkup(scoped ? el(Root, null, group) : group);
    };
    return ui;
}

test("late playset loading can run the CS2M registrar again before other mods", () => {
    const register = fixture("join").loadRegistrar();
    // The game clears extensions and panels on reload, but retains added module paths.
    const paths = new Set();
    for (let pass = 0; pass < 2; pass++) {
        const extensions = [];
        const panels = [];
        register({
            add(path) {
                assert.ok(!paths.has(path), "Module already registered: " + path);
                paths.add(path);
            },
            extend: (_, name) => extensions.push(name),
            append: target => panels.push(target)
        });
        assert.ok(extensions.includes("MenuUI"));
        assert.ok(extensions.includes("PauseMenu"));
        assert.deepEqual(panels, ["Game", "GameBottomRight", "GameBottomRight", "GameBottomRight"]);
    }
});

test("reopening Join after leaving a city re-enables the footer and saved servers", () => {
    const ui = fixture("join");
    const label = "127.0.0.1:4230\tBen";
    ui.state.SavedServers = [label];
    ui.state.UpdateState = "current";
    const join = () => {
        const html = ui.render(0, true);
        assert.match(html, /Servers\.connect.*<button>CS2M\.UI\.JoinGame<\/button>/);
        assert.ok(ui.buttons.every(action => typeof action === "function"));
        ui.selectFooter();
        assert.equal(ui.trigger, "JoinGame");
    };
    const locked = () => {
        const html = ui.render(0, true);
        assert.match(html, /<button disabled="">CS2M\.UI\.JoinGame<\/button>/);
        assert.match(html, /Servers\.save.*Servers\.connect.*Servers\.forget.*Update\.check/);
        assert.deepEqual(ui.buttons, [null, null, null, null]);
        assert.equal(ui.selectFooter, null);
    };
    join();
    ui.state.PlayerStatus = "DIRECT_CONNECT";
    locked();
    ui.state.PlayerStatus = "LOADING_MAP";
    locked();
    ui.state.PlayerStatus = "PLAYING";
    locked();
    assert.equal(ui.render(0, false), "native");
    ui.state.PlayerStatus = "INACTIVE";
    join();
    ui.state.RestoreStatus = "busy";
    locked();
    ui.state.RestoreStatus = "";
    ui.render(0, true);
    ui.buttons[1]();
    assert.equal(ui.trigger, "JoinSavedServer");
    assert.deepEqual(ui.args, [label]);
});

test("saved profiles expose only their address and login and connect without refilling the form", () => {
    const ui = fixture("join");
    const label = "127.0.0.1:4230\tBen";
    ui.state.SavedServers = [label, "127.0.0.1:4231\tOther"];
    ui.state.Password = "fake-test-value";
    const html = ui.settings("INACTIVE");
    assert.match(html, /127.0.0.1:4230.*Ben.*Servers.connect.*Servers.forget/);
    assert.doesNotMatch(html, /fake-test-value/);
    assert.equal(ui.buttons.length, 5);
    ui.buttons[0]();
    assert.equal(ui.trigger, "SaveServer");
    assert.deepEqual(ui.args, []);
    ui.buttons[1]();
    assert.equal(ui.trigger, "JoinSavedServer");
    assert.deepEqual(ui.args, [label]);
    ui.buttons[4]();
    assert.equal(ui.trigger, "ForgetServer");
    assert.deepEqual(ui.args, [ui.state.SavedServers[1]]);
    ui.state.SavedServerStatus = "unavailable";
    assert.match(ui.settings("INACTIVE"), /Servers.unavailable/);
    assert.match(ui.settings("PLAYING"), /Servers\.save/);
    assert.ok(ui.buttons.every(action => action === null));
    ui.state.RestoreStatus = "busy";
    assert.match(ui.settings("INACTIVE"), /Servers\.save/);
    assert.ok(ui.buttons.every(action => action === null));
    assert.equal(fixture("host").settings("INACTIVE").includes("Servers."), false);
});

test("host startup errors and connection guidance appear on the appropriate screen", () => {
    const host = fixture("host");
    const join = fixture("join");
    assert.match(host.settings("INACTIVE"), /HostNetworkHint/);
    for (const error of ["CS2M.UI.InvalidPort", "CS2M.UI.HostStartFailed"]) {
        host.state.HostError = error;
        assert.ok(host.settings("INACTIVE").includes(error));
        assert.ok(!host.settings("PLAYING").includes(error));
        assert.ok(!join.settings("INACTIVE").includes(error));
    }
    join.state.JoinErrorMessage = ["CS2M.UI.JoinError.HandshakeFailed"];
    assert.match(join.settings("INACTIVE"), /JoinError.HandshakeFailed/);
    join.state.JoinErrorMessage = ["precondition:DLCS_MISMATCH", "DLC #64", "DLC #32",
        "precondition:MOD_BUILDS", "Traffic 1.0", "precondition:MODS_MISMATCH", "City Pack", ""];
    assert.match(join.settings("INACTIVE"),
        /DLCS_MISMATCH.server DLC #64.*DLCS_MISMATCH.client DLC #32.*MOD_BUILDS Traffic 1.0.*MODS_MISMATCH.server City Pack/);
    const dir = path.join(__dirname, "../../lang");
    for (const file of fs.readdirSync(dir).filter(name => name.endsWith(".json"))) {
        const locale = JSON.parse(fs.readFileSync(path.join(dir, file), "utf8"));
        for (const key of ["InvalidPort", "HostStartFailed", "HostNetworkHint", "SessionLost", "JoinError.HandshakeFailed", "JoinError.MOD_BUILDS"])
            assert.ok(locale["CS2M.UI." + key]?.trim(), file + " " + key);
    }
});

test("only the host can allow different mod versions before and during play", () => {
    const host = fixture("host");
    const join = fixture("join");
    for (const status of ["INACTIVE", "PLAYING"]) {
        assert.doesNotMatch(join.settings(status), /AllowDifferentModVersions/);
        assert.equal(join.toggle, null);
        assert.match(host.settings(status), /AllowDifferentModVersions.*AllowDifferentModVersions\.Hint/);
        assert.equal(host.toggle.checked, false);
        host.toggle.select();
        assert.equal(host.trigger, "setAllowDifferentModVersions");
        assert.deepEqual(host.args, [true]);
        host.settings(status);
        assert.equal(host.toggle.checked, false);
        host.state.allowDifferentModVersions = true;
        host.settings(status);
        assert.equal(host.toggle.checked, true);
        host.toggle.select();
        assert.equal(host.trigger, "setAllowDifferentModVersions");
        assert.deepEqual(host.args, [false]);
        host.state.allowDifferentModVersions = false;
    }
});

test("compatibility labels and fallback messages exist in each language", () => {
    const dir = path.join(__dirname, "../../lang");
    const keys = ["Tab.Mod", "Tab.Content", "Tab.DLC", "Empty", "Inactive"].map(s => "." + s);
    for (const status of ["Synced", "Standard", "Local", "Simulation", "Content", "Unknown", "Unsupported"]) {
        keys.push("[" + status + "]", ".Hint." + status);
    }
    for (const file of fs.readdirSync(dir).filter(name => name.endsWith(".json"))) {
        const locale = JSON.parse(fs.readFileSync(path.join(dir, file), "utf8"));
        assert.ok(locale["CS2M.UI.AllowDifferentModVersions"]?.trim(), file);
        assert.ok(locale["CS2M.UI.AllowDifferentModVersions.Hint"]?.trim(), file);
        for (const key of keys) {
            assert.ok(locale["CS2M.UI.Compatibility" + key]?.trim(), file + " " + key);
        }
    }
});

for (const menu of ["host", "join"]) {
    test(menu + " groups compatibility rows without replacing the native footer", () => {
        const ui = fixture(menu);
        ui.state.modSupport = [
            {name: "Inactive", category: "Mod", support: "Standard", installed: false},
            {name: "City Pack", category: "Content", support: "Content", installed: true},
            {name: "Move It", category: "Mod", support: "Synced", version: "0.5.16", detail: "CS2M.UI.ModDetail.MoveIt"},
            {name: "Broken", category: "Mod", support: "Unsupported"},
            {name: "Other version", category: "Mod", support: "Unknown", client_side: true, detail: "stale.detail"},
            {name: "DLC: Radio", support: "Supported", client_side: true}
        ];
        const show = () => ui.render(0, true);
        const mods = show();
        assert.deepEqual(ui.tabs.map(t => t.pressed), [true, false, false]);
        assert.match(mods, /Move It.*0\.5\.16.*Compatibility\[Synced\].*CS2M.UI.ModDetail.MoveIt/);
        assert.match(mods, /Broken.*Compatibility.Hint.Unsupported.*Inactive.*Compatibility.Inactive/);
        assert.match(mods, /Other version.*Compatibility.Hint.Unknown/);
        assert.doesNotMatch(mods, /City Pack|Radio|stale\.detail/);
        ui.tabs[1].select();
        const packs = show();
        assert.match(packs, /City Pack.*Compatibility\[Content\]/);
        assert.doesNotMatch(packs, /Move It|Radio/);
        ui.tabs[2].select();
        assert.match(show(), /Radio.*Compatibility\[Local\]/);
        ui.state.modSupport = [];
        assert.match(show(), /Compatibility.Empty.*<button>/);
        ui.selectFooter();
        assert.equal(ui.trigger, menu === "host" ? "HostGame" : "JoinGame");
    });
    test(menu + " shows update checks above markers and blocks staging without the helper", () => {
        const ui = fixture(menu);
        assert.doesNotMatch(ui.settings("INACTIVE"), /Update\./);
        ui.state.UpdateState = "checking";
        assert.match(ui.settings("INACTIVE"), /input.*logs.*Update\.checking.*Update\.check.*markers:Alex/);
        assert.equal(ui.buttons.at(-1), null);
        ui.state.UpdateState = "timeout";
        assert.match(ui.settings("INACTIVE"), /Update\.timeout.*Update\.check/);
        ui.buttons.at(-1)();
        assert.equal(ui.trigger, "CheckUpdate");
        ui.state.UpdaterMissing = true;
        ui.state.UpdateState = "current";
        assert.match(ui.settings("INACTIVE"), /Update\.current.*Update\.missingHelper.*Update\.check/);
        ui.state.UpdateState = "available";
        ui.state.AvailableVersion = "1.9.9";
        const missing = ui.settings("INACTIVE");
        assert.match(missing, /1\.9\.9.*Update\.missingHelper.*Update\.check/);
        assert.doesNotMatch(missing, /Update\.stage/);
        ui.buttons.at(-1)();
        assert.equal(ui.trigger, "CheckUpdate");
        ui.state.UpdaterMissing = false;
        assert.match(ui.settings("INACTIVE"), /Update\.available.*Update\.stage/);
        ui.buttons.at(-1)();
        assert.equal(ui.trigger, "StageUpdate");
        for (const status of ["preparing", "queued"]) {
            ui.state.UpdateState = status;
            assert.match(ui.settings("INACTIVE"), /Update\.stage/);
            assert.equal(ui.buttons.at(-1), null);
        }
    });
    test(menu + " keeps marker settings below log export while playing", () => {
        const ui = fixture(menu);
        assert.match(ui.settings("INACTIVE"), /input.*logsmarkers:Alex/);
        assert.match(ui.settings("PLAYING"), /locked.*logsmarkers:Alex/);
    });
    test(menu + " replaces only its native menu and preserves the close action", () => {
        const ui = fixture(menu);
        assert.equal(ui.render(0, false), "native");
        assert.match(ui.render(0, true), /^<div>multiplayer.*<button>/);
        assert.equal(ui.focus, menu === "host" ? 10 : 0);
        assert.match(ui.render(null, true), /^<div>multiplayer.*<button>/);
        assert.equal(ui.focus, 99);
        ui.back();
        assert.equal(ui.trigger, menu === "host" ? "HideHostGameMenu" : "HideJoinGameMenu");
        assert.equal(ui.render(0, false), "native");
        assert.equal(ui.render(1, true), "native");
        assert.equal(ui.render(0, true, false), "native");
        if (menu === "host") {
            ui.trigger = null;
            ui.pause();
            assert.equal(ui.trigger, "HideHostGameMenu");
        }
    });
}
