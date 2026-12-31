const assert = require("node:assert/strict");
const test = require("node:test");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const ts = require("typescript");

// Render the real panel with a controlled scroll viewport and frame clock.
function fixture() {
    const calls = [], refs = [];
    const view = {scrollHeight: 1200, offsetHeight: 200, scrollTop: 1000};
    const controller = {scrollTo: (x, y) => calls.push(y)};
    let ref, frame, last, effect, history, props;
    const modules = {
        react: {
            useRef: initial => refs[ref++] ??= {current: initial},
            useCallback: cb => cb,
            useEffect: (cb, deps) => {
                if (deps[0] !== last) effect = cb;
                last = deps[0];
            }
        },
        "react/jsx-runtime": {jsx, jsxs: jsx},
        "cs2/api": {bindValue: (_, key) => key, useValue: key => key === "ChatMessages" ? history : "host"},
        "cs2/l10n": {useLocalization: () => ({translate: id => id})},
        "cs2/modding": {getModule: (_, name) => name === "useScrollController" ? () => controller : {}},
        "cs2/ui": {Scrollable: "viewport"},
        "./chat.module.scss": {default: {}},
        "../../mod.json": {default: require("../mod.json")},
        "./join-game-menu": {}, "./map-progress": {}, api: {}
    };
    function jsx(type, attributes) {
        if (type !== "viewport") return;
        props = attributes;
        props.ref.current = view;
    }
    const file = path.resolve(__dirname, "../src/screens/chat.tsx");
    const {outputText} = ts.transpileModule(fs.readFileSync(file, "utf8"), {
        compilerOptions: {jsx: ts.JsxEmit.ReactJSX, target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.CommonJS}
    });
    const exports = {};
    vm.runInNewContext(outputText, {exports, require: name => modules[name],
        window: {requestAnimationFrame: cb => { frame = cb; }, cancelAnimationFrame: () => { frame = null; }}
    }, {filename: file});
    return {
        calls,
        render(tail) {
            history = Array.from({length: 200}, (_, i) => ({id: tail - 199 + i, user: "host", text: "ok"}));
            ref = 0;
            effect = undefined;
            exports.ChatPanel({});
            assert.equal(props.autoScroll, false);
            effect?.();
        },
        scroll(y) { view.scrollTop = y; props.onScroll(); },
        flush() { frame?.(); frame = null; }
    };
}

test("Chat follows a new message at the 200 message limit and stops if the reader scrolls up", () => {
    const ui = fixture();
    ui.render(200);
    ui.flush();
    assert.deepEqual(ui.calls, [1200, 1200]);
    ui.render(201);
    ui.scroll(500);
    ui.flush();
    ui.render(202);
    ui.flush();
    assert.equal(ui.calls.length, 3);
    ui.scroll(1000);
    ui.render(203);
    ui.flush();
    assert.equal(ui.calls.length, 5);
    const reopened = fixture();
    reopened.render(203);
    assert.deepEqual(reopened.calls, [1200]);
});
