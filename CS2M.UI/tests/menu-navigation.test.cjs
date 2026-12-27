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
    const state = {modSupport: [], PlayerStatus: "INACTIVE", JoinErrorMessage: [], SavedServers: []};
    const ui = {state, buttons: []};
    const passthrough = ({children}) => children;
    const modules = {
        "react": React,
        "react/jsx-runtime": require("react/jsx-runtime"),
        "../../mod.json": {default: {id: "CS2M"}},
        "cs2/api": {
            bindValue: (_, name) => name,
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
        "cs2/ui": {Scrollable: passthrough, Button: ({onSelect, children}) => {
            ui.buttons.push(onSelect);
            return children;
        }}, "cs2/l10n": {
            LocalizedString: ({id}) => id, useLocalization: () => ({translate: id => id})
        },
        "../util/export-logs": {ExportLogs: () => "logs"},
        "../util/input-field": {InputField: ({disabled}) => disabled ? "locked" : "input"},
        "api": {}, "../api": {},
        "./marker-settings": {MarkerSettings: ({username}) => "markers:" + username},
        "./host-recovery": {HostRecovery: () => null, restoreStatus: "RestoreStatus"}, "./mod-updates": {ModUpdates: () => null}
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
    modules["./saved-servers"] = load("screens/saved-servers.tsx");
    modules["../screens/join-game-menu"] = load("screens/join-game-menu.tsx");
    modules["../screens/host-game-menu"] = load("screens/host-game-menu.tsx");
    ui.settings = status => {
        ui.buttons.length = 0;
        state.PlayerStatus = status;
        state.Username = "Alex";
        const screen = modules["../screens/" + menu + "-game-menu"];
        return renderToStaticMarkup(el(menu === "join" ? screen.JoinGameSettings : screen.HostGameSettings));
    };
    const {menuRoot, MenuUIExtensions} = load("extends/main-menu.tsx");
    const Root = menuRoot(menu)(passthrough);
    const Group = MenuUIExtensions(passthrough);
    const Native = () => "native";
    ui.render = (slot, visible, scoped = true) => {
        ui.buttons.length = 0;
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

test("reopening Join after leaving a city re-enables the footer and saved servers", () => {
    const ui = fixture("join");
    const label = "127.0.0.1:4230\tBen";
    ui.state.SavedServers = [label];
    const join = () => {
        const html = ui.render(0, true);
        assert.match(html, /Servers\.connect.*<button>CS2M\.UI\.JoinGame<\/button>/);
        ui.selectFooter();
        assert.equal(ui.trigger, "JoinGame");
    };
    const locked = () => {
        const html = ui.render(0, true);
        assert.match(html, /<button disabled="">CS2M\.UI\.JoinGame<\/button>/);
        assert.doesNotMatch(html, /Servers\./);
        assert.equal(ui.selectFooter, null);
    };
    join();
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
    assert.doesNotMatch(ui.settings("PLAYING"), /Servers\./);
    ui.state.RestoreStatus = "busy";
    assert.doesNotMatch(ui.settings("INACTIVE"), /Servers\./);
    assert.equal(fixture("host").settings("INACTIVE").includes("Servers."), false);
});

for (const menu of ["host", "join"]) {
    test(menu + " keeps marker settings below log export while playing", () => {
        const ui = fixture(menu);
        assert.match(ui.settings("INACTIVE"), /input.*logsmarkers:Alex/);
        assert.match(ui.settings("PLAYING"), /lockedlogsmarkers:Alex/);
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
