"use strict";

const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const assert = require("node:assert/strict");

const sourcePath = path.resolve(
    __dirname,
    "../../src/CadenceStudio.App/Views/AmazonMusicView.xaml.cs"
);

const source = fs.readFileSync(sourcePath, "utf8");

const matches = Array.from(
    source.matchAll(/const string script = """([\s\S]*?)""";/g)
);

assert.equal(
    matches.length,
    1,
    "Expected exactly one production playback script"
);

const script = new vm.Script(matches[0][1]);
const trustedOrigin = "https://music.amazon.com";

let passed = 0;
let failed = 0;

function check(name, test) {
    try {
        test();
        passed++;
        console.log(`PASS ${name}`);
    } catch (error) {
        failed++;
        console.error(`FAIL ${name}: ${error.message}`);
    }
}

function media({
    paused = false,
    ended = false,
    behavior = "normal"
} = {}) {
    return {
        paused,
        ended,
        calls: 0,

        pause() {
            this.calls++;

            if (behavior === "throw")
                throw new Error("Synthetic pause failure");

            if (behavior === "normal")
                this.paused = true;

            if (behavior === "end")
                this.ended = true;
        }
    };
}

function execute(origin, elements, queryHook) {
    let queries = 0;

    const context = vm.createContext({
        window: {
            location: { origin }
        },

        document: {
            querySelectorAll(selector) {
                assert.equal(selector, "audio, video");
                queries++;

                return queryHook
                    ? queryHook(queries, elements)
                    : elements;
            }
        }
    });

    const result = script.runInContext(context, {
        timeout: 1000
    });

    assert.equal(typeof result, "boolean");

    return { result, queries };
}

check("Single active media element pauses", () => {
    const a = media();

    assert.equal(execute(trustedOrigin, [a]).result, true);
    assert.equal(a.paused, true);
    assert.equal(a.calls, 1);
});

check("Multiple active media elements all pause", () => {
    const elements = [media(), media(), media()];

    assert.equal(execute(trustedOrigin, elements).result, true);
    assert.ok(elements.every(x => x.paused && x.calls === 1));
});

check("Already paused elements remain untouched", () => {
    const idle = media({ paused: true });
    const active = media();

    assert.equal(
        execute(trustedOrigin, [idle, active]).result,
        true
    );

    assert.equal(idle.calls, 0);
    assert.equal(active.calls, 1);
});

check("Ended elements remain untouched", () => {
    const ended = media({ ended: true });
    const active = media();

    assert.equal(
        execute(trustedOrigin, [ended, active]).result,
        true
    );

    assert.equal(ended.calls, 0);
});

check("Empty document cannot report pause success", () => {
    assert.equal(execute(trustedOrigin, []).result, false);
});

check("Already paused document cannot report new success", () => {
    const a = media({ paused: true });

    assert.equal(execute(trustedOrigin, [a]).result, false);
    assert.equal(a.calls, 0);
});

check("Ended document cannot report new success", () => {
    const a = media({ ended: true });

    assert.equal(execute(trustedOrigin, [a]).result, false);
    assert.equal(a.calls, 0);
});

check("Ineffective pause reports failure", () => {
    const a = media({ behavior: "noop" });

    assert.equal(execute(trustedOrigin, [a]).result, false);
    assert.equal(a.paused, false);
});

check("Partial pause cannot report complete success", () => {
    const good = media();
    const bad = media({ behavior: "noop" });

    assert.equal(
        execute(trustedOrigin, [good, bad]).result,
        false
    );

    assert.equal(good.paused, true);
    assert.equal(bad.paused, false);
});

check("Thrown pause exception cannot report success", () => {
    const a = media({ behavior: "throw" });

    assert.equal(execute(trustedOrigin, [a]).result, false);
});

check("One failed element does not prevent remaining attempts", () => {
    const bad = media({ behavior: "throw" });
    const good = media();

    assert.equal(
        execute(trustedOrigin, [bad, good]).result,
        false
    );

    assert.equal(good.paused, true);
    assert.equal(good.calls, 1);
});

check("Media ending during pause is accepted", () => {
    const a = media({ behavior: "end" });

    assert.equal(execute(trustedOrigin, [a]).result, true);
    assert.equal(a.ended, true);
});

check("Newly active element during final scan causes failure", () => {
    const original = media();
    const newcomer = media();

    const result = execute(
        trustedOrigin,
        [original],
        (query, elements) =>
            query === 1
                ? elements
                : [...elements, newcomer]
    );

    assert.equal(result.result, false);
    assert.equal(original.paused, true);
    assert.equal(newcomer.paused, false);
});

check("Media restarting before final scan causes failure", () => {
    const a = media();

    const result = execute(
        trustedOrigin,
        [a],
        (query, elements) => {
            if (query === 2)
                a.paused = false;

            return elements;
        }
    );

    assert.equal(result.result, false);
});

const rejectedOrigins = [
    ["HTTP Amazon Music", "http://music.amazon.com"],
    ["Amazon authentication", "https://www.amazon.com"],
    ["Unrelated HTTPS origin", "https://example.com"],
    ["Deceptive hostname", "https://music.amazon.com.example.com"],
    ["Nonstandard port", "https://music.amazon.com:8443"],
    ["Opaque origin", "null"],
    ["Empty origin", ""]
];

for (const [name, origin] of rejectedOrigins) {
    check(`Reject ${name} before DOM access`, () => {
        const a = media();
        const result = execute(origin, [a]);

        assert.equal(result.result, false);
        assert.equal(result.queries, 0);
        assert.equal(a.calls, 0);
        assert.equal(a.paused, false);
    });
}

console.log(`Checks: ${passed + failed}`);
console.log(`Passed: ${passed}`);
console.log(`Failures: ${failed}`);

process.exitCode = failed === 0 ? 0 : 1;
