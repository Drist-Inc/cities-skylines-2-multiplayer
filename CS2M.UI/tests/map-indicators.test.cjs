// node --test CS2M.UI/tests/map-indicators.test.cjs
const assert = require("node:assert/strict");
const test = require("node:test");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const ts = require("typescript");
const React = require("react");
const {renderToStaticMarkup} = require("react-dom/server");

const source = path.join(__dirname, "../src/screens/map-indicators");
const {outputText} = ts.transpileModule(fs.readFileSync(source + ".tsx", "utf8"), {
    compilerOptions: {jsx: ts.JsxEmit.ReactJSX, module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2020}
});

function fixture() {
    const state = {PlayerStatus: "PLAYING", MapIndicators: []};
    const modules = {
        "react/jsx-runtime": require("react/jsx-runtime"),
        "../../mod.json": {default: {id: "CS2M"}},
        "./join-game-menu": {playerStatus: "PlayerStatus"},
        "./map-indicators.module.scss": {default: new Proxy({}, {get: (_, name) => name})},
        "cs2/api": {
            bindValue: (_, name) => name,
            useValue: name => state[name]
        }
    };
    const exports = {};
    vm.runInNewContext(outputText, {exports, require: name => modules[name]});
    const render = changes => {
        Object.assign(state, changes);
        return renderToStaticMarkup(React.createElement(exports.MapIndicators));
    };
    return {render};
}

test("cursor names are escaped and placed inward at opposite corners", () => {
    const {render} = fixture();
    const html = render({MapIndicators: [
        {id: 1, kind: "cursor", x: 0, y: 0, scale: 0.75, color: 2, text: "<guest>"},
        {id: 2, kind: "cursor", x: 1, y: 1, scale: 1.5, color: 7, text: "Другой игрок"}
    ]});
    assert.match(html, /left:0%.*top:0%.*font-size:12rem.*#4df28c.*&lt;guest&gt;/);
    assert.match(html, /left:100%.*top:100%.*right:14rem.*bottom:0rem.*font-size:24rem.*#ffffff.*Другой игрок/);
    assert.equal(render({PlayerStatus: "LOADING_MAP"}), "");
    assert.equal(render({PlayerStatus: "PLAYING", MapIndicators: []}), "");
});

test("cursor and caption share one moving anchor even during a fast pan", () => {
    const {render} = fixture();
    for (const x of [0.1, 0.9, 0.3]) {
        const cursor = {id: 5, kind: "cursor", x, y: 0.5, scale: 1, color: 2};
        const html = render({MapIndicators: [{...cursor, text: "Guest"}]});
        assert.ok(html.includes(`class="cursor" style="left:${x * 100}%;top:50%"`));
        assert.match(html, /class="dot"[^>]*><\/div><div class="label"[^>]*>Guest<\/div><\/div>/);
        assert.equal(html.match(/%/g).length, 2);
        const hidden = render({MapIndicators: [{...cursor, text: ""}]});
        assert.match(hidden, /class="dot"/);
        assert.doesNotMatch(hidden, /class="label"/);
    }
});

test("pin and arrow preserve projection, scale, color and heading without taking clicks", () => {
    const {render} = fixture();
    const html = render({MapIndicators: [
        {id: 4, kind: "pin", x: 0.25, y: 0.5, scale: 2.5, color: 1},
        {id: 5, kind: "arrow", x: 0.75, y: 0.12, scale: 0.5, angle: -45, color: 4}
    ]});
    assert.match(html, /left:25%.*top:50%.*scale\(2\.5\).*class="pin".*#33d9ff/);
    assert.match(html, /class="arrow".*left:75%.*top:12%.*scale\(0\.5\).*#ff598c.*rotate\(-45deg\)/);
    assert.equal(html.replace(/<[^>]*>/g, ""), "");
    assert.match(fs.readFileSync(source + ".module.scss", "utf8"), /\.layer,\s*\.layer \*\s*\{\s*pointer-events: none/);
});
