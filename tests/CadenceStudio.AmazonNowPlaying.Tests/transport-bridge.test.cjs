"use strict";

const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const source = fs.readFileSync(
    path.resolve(
        __dirname,
        "../../src/CadenceStudio.App/Services/AmazonTransportBridge.cs"
    ),
    "utf8"
);

const scripts = [...source.matchAll(/"""([\s\S]*?)"""/g)];

assert.equal(
    scripts.length, 1,
    "Expected exactly one production transport script"
);

const template = scripts[0][1].trim();

assert.equal(
    template.split("__EXPECTED_JSON__").length,
    2,
    "Expected exactly one snapshot placeholder"
);

let passed = 0;
let failed = 0;

const ids = {
    next: "IconButton,MiniPlayer_NextButton",
    previous: "IconButton,MiniPlayer_PreviousButton",
    play: "IconButton,MiniPlayer_Play",
    pause: "IconButton,MiniPlayer_Pause"
};

function run(options = {}) {
    const clicks = [];

    const expected = {
        title: "Test Song",
        artist: "Test Artist",
        album: "Test Album",
        playing: true,
        selector: ids.next,
        ...options.expected
    };

    const metadata = {
        title: "Test Song",
        artist: "Test Artist",
        album: "Test Album",
        ...options.metadata
    };

    class HTMLButtonElement {
        constructor(id, properties = {}) {
            this.id = id;
            this.isConnected = true;
            this.disabled = false;
            this.ariaDisabled = null;
            this.visible = true;
            Object.assign(this, properties);
        }

        getAttribute(name) {
            return name === "aria-disabled"
                ? this.ariaDisabled
                : null;
        }

        getClientRects() {
            return this.visible ? [{}] : [];
        }

        click() {
            clicks.push(this.id);
        }
    }

    const media = {
        readyState: 4,
        ended: false,
        duration: 180,
        currentTime: 12,
        paused: false,
        muted: false,
        ...options.media
    };

    const buttons = options.buttons
        ? options.buttons.map(b =>
            b.plain
                ? { ...b, click() { clicks.push("unexpected"); } }
                : new HTMLButtonElement(b.id, b))
        : [
            new HTMLButtonElement(
                expected.selector,
                options.button
            )
        ];

    const context = {
        window: {
            location: {
                origin: options.origin ??
                    "https://music.amazon.com"
            }
        },
        navigator: options.noSession
            ? {}
            : {
                mediaSession: {
                    metadata: options.noMetadata
                        ? null
                        : metadata
                }
            },
        HTMLButtonElement,
        document: {
            querySelectorAll(selector) {
                if (selector === "audio, video")
                    return options.mediaElements ?? [media];

                const match = selector.match(
                    /^button\[data-testid="([^"]+)"\]$/
                );

                if (!match)
                    throw new Error("Unexpected selector");

                return buttons.filter(b => b.id === match[1]);
            }
        }
    };

    const script = template.replace(
        "__EXPECTED_JSON__",
        JSON.stringify(expected)
    );

    const result = vm.runInNewContext(
        script, context, { timeout: 1000 }
    );

    return { result, clicks };
}

function check(name, options, expectedResult) {
    try {
        const actual = run(options);

        assert.equal(actual.result, expectedResult);

        assert.deepEqual(
            actual.clicks,
            expectedResult
                ? [options.expected?.selector ?? ids.next]
                : []
        );

        console.log(`PASS: ${name}`);
        passed++;
    } catch (error) {
        console.error(`FAIL: ${name}: ${error.message}`);
        failed++;
    }
}

check("Next operates exact button", {}, true);

check("Previous operates exact button", {
    expected: { selector: ids.previous }
}, true);

check("Pause operates exact button", {
    expected: { selector: ids.pause }
}, true);

check("Play operates exact button", {
    expected: { playing: false, selector: ids.play },
    media: { paused: true }
}, true);

check("Foreign origin rejected", {
    origin: "https://example.com"
}, false);

check("Authentication origin rejected", {
    origin: "https://www.amazon.com"
}, false);

check("Deceptive hostname rejected", {
    origin: "https://music.amazon.com.example.com"
}, false);

check("Non-HTTPS origin rejected", {
    origin: "http://music.amazon.com"
}, false);

check("Missing media session rejected", {
    noSession: true
}, false);

check("Missing metadata rejected", {
    noMetadata: true
}, false);

check("Changed title rejected", {
    metadata: { title: "Different Song" }
}, false);

check("Changed artist rejected", {
    metadata: { artist: "Different Artist" }
}, false);

check("Changed album rejected", {
    metadata: { album: "Different Album" }
}, false);

check("Metadata whitespace normalized", {
    metadata: { title: "  Test Song  " }
}, true);

check("Bounded metadata normalized", {
    expected: { title: "X".repeat(512) },
    metadata: { title: "X".repeat(600) }
}, true);

check("Stale playing state rejected", {
    media: { paused: true }
}, false);

check("Stale paused state rejected", {
    expected: { playing: false, selector: ids.play }
}, false);

check("Muted media rejected", {
    media: { muted: true }
}, false);

check("Ended media rejected", {
    media: { ended: true }
}, false);

check("Unready media rejected", {
    media: { readyState: 1 }
}, false);

check("Invalid duration rejected", {
    media: { duration: Infinity }
}, false);

check("Invalid position rejected", {
    media: { currentTime: NaN }
}, false);

check("Missing media rejected", {
    mediaElements: []
}, false);

const validMedia = {
    readyState: 4,
    ended: false,
    duration: 180,
    currentTime: 12,
    paused: false,
    muted: false
};

check("Multiple playing elements rejected", {
    mediaElements: [
        { ...validMedia },
        { ...validMedia }
    ]
}, false);

check("Unique playing element accepted", {
    mediaElements: [
        { ...validMedia },
        { ...validMedia, paused: true }
    ]
}, true);

check("Multiple paused elements rejected", {
    expected: { playing: false, selector: ids.play },
    mediaElements: [
        { ...validMedia, paused: true },
        { ...validMedia, paused: true }
    ]
}, false);

check("Missing button rejected", {
    buttons: []
}, false);

check("Duplicate buttons rejected", {
    buttons: [
        { id: ids.next },
        { id: ids.next }
    ]
}, false);

check("Disabled button rejected", {
    button: { disabled: true }
}, false);

check("ARIA-disabled button rejected", {
    button: { ariaDisabled: "true" }
}, false);

check("Disconnected button rejected", {
    button: { isConnected: false }
}, false);

check("Hidden button rejected", {
    button: { visible: false }
}, false);

check("Non-button element rejected", {
    buttons: [{ id: ids.next, plain: true }]
}, false);

check("Wrong transport button rejected", {
    buttons: [{ id: ids.previous }]
}, false);

check("Wrong toggle direction rejected", {
    expected: { selector: ids.pause },
    buttons: [{ id: ids.play }]
}, false);

console.log(`RESULT: ${passed} passed, ${failed} failed`);
process.exitCode = failed === 0 ? 0 : 1;
