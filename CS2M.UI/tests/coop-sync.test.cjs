const assert = require("node:assert/strict");
const test = require("node:test");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const ts = require("typescript");
const React = require("react");
const {renderToStaticMarkup} = require("react-dom/server");

const source = fs.readFileSync(path.join(__dirname, "../src/screens/coop.tsx"), "utf8");
const {outputText} = ts.transpileModule(source, {compilerOptions: {
    jsx: ts.JsxEmit.ReactJSX, module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2020
}});
const modules = {
    react: React, "react/jsx-runtime": require("react/jsx-runtime"),
    "../../mod.json": {default: {id: "CS2M"}},
    "cs2/api": {bindValue: () => null},
    "cs2/ui": {Button: ({children}) => React.createElement("button", null, children)},
    "cs2/l10n": {LocalizedString: ({id}) => id, useLocalization: () => ({translate: id => id})}
};
const fixture = {};
vm.runInNewContext(outputText, {exports: fixture, require: name => modules[name] || {default: {}}});
test("recovery requires a host decision, never retries an unknown deletion", () => {
    const display = (reviewState, canRetry = true) => renderToStaticMarkup(React.createElement(fixture.Recovery, {
        data: {viewKey: "9", reviewKey: "9/2/5", reviewLocated: true, reviewCount: 1,
            reviewSeq: 5, reviewTool: "Bulldoze Tool", reviewState, canRetry}
    }));
    assert.match(display("unknown"), /returnView/);
    assert.match(display("unknown"), /checkEdit/);
    assert.match(display("unknown"), /Coop.show/);
    for (const state of ["query", "waiting", "unknown", "changed"])
        assert.doesNotMatch(display(state), /retryEdit/);
    for (const state of ["missing", "declined"]) {
        assert.match(display(state), /retryEdit/);
        assert.doesNotMatch(display(state, false), /retryEdit/);
    }
});
const status = fields => renderToStaticMarkup(React.createElement(fixture.SyncStatus, {
    data: {state: "ready", received: 61, processed: 61, applied: 61, ping: 0, queue: 0, outbox: 0, ...fields}
}));

test("a missing packet names the next edit, while an unresolved local edit keeps its own number", () => {
    const gap = status({gap: true, state: "gap"});
    assert.match(gap, /waitingRevision<\/span><span>62</);
    assert.doesNotMatch(gap, /processed/);
    const failed = status({state: "failed", failed: 33, applied: 32, reason: "Incomplete construction bindings"});
    assert.match(failed, /processed<\/span><span>61</);
    assert.match(failed, /appliedThrough<\/span><span>32</);
    assert.match(failed, /#33/);
    assert.doesNotMatch(failed, /waitingRevision/);
    for (const host of [false, true]) assert.doesNotMatch(status({host}), /waitingRevision|processed/);
});
