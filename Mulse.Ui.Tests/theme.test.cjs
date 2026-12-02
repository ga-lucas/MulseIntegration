const { test } = require('node:test');
const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = readFileSync(path.join(__dirname, '..', 'Mulse.Ui', 'wwwroot', 'js', 'theme.js'), 'utf8');
const themes = ['light', 'dark', 'purple', 'green', 'blue', 'high-contrast'];

function setup({ saved = null, dark = false, blocked = false } = {}) {
    const events = {};
    const warnings = [];
    const storage = new Map(saved === null ? [] : [['mulse.theme', saved]]);
    class HTMLSelectElement {
        constructor(isTheme = true) { this.isTheme = isTheme; this.value = 'system'; }
        matches(selector) { return this.isTheme && selector === '[data-theme-select]'; }
    }
    let select = new HTMLSelectElement();
    const systemTheme = {
        matches: dark,
        addEventListener: (name, callback) => { events[`system:${name}`] = callback; }
    };
    const document = {
        documentElement: { dataset: {} },
        querySelectorAll: () => [select],
        addEventListener: (name, callback) => { events[name] = callback; }
    };
    const window = {
        matchMedia: () => systemTheme,
        localStorage: {
            getItem(key) {
                if (blocked) throw new Error('Storage unavailable');
                return storage.get(key) ?? null;
            },
            setItem(key, value) {
                if (blocked) throw new Error('Storage unavailable');
                storage.set(key, value);
            },
            removeItem(key) {
                if (blocked) throw new Error('Storage unavailable');
                storage.delete(key);
            }
        },
        addEventListener: (name, callback) => { events[`window:${name}`] = callback; }
    };
    vm.runInNewContext(source, { window, document, HTMLSelectElement, console: { warn: (...args) => warnings.push(args) } });
    return {
        theme: () => document.documentElement.dataset.theme,
        selected: () => select.value,
        choose(value) { select.value = value; events.change({ target: select }); },
        unrelated() { events.change({ target: new HTMLSelectElement(false) }); events.change({ target: {} }); },
        system(dark) { systemTheme.matches = dark; events['system:change'](); },
        remount() { select = new HTMLSelectElement(); },
        refresh: window.mulseTheme.refresh,
        events, storage, warnings
    };
}

test('refreshes remounted controls after interactive rendering and navigation', () => {
    const app = setup({ saved: 'purple' });
    for (const refresh of [app.refresh, app.events.DOMContentLoaded, app.events.enhancedload]) {
        app.remount();
        assert.equal(app.selected(), 'system');
        refresh();
        assert.equal(app.selected(), 'purple');
        assert.equal(app.theme(), 'purple');
    }
});

test('follows system appearance until explicitly selected and can return to it', () => {
    const app = setup();
    assert.equal(app.theme(), 'light');
    assert.equal(app.selected(), 'system');
    app.system(true);
    assert.equal(app.theme(), 'dark');
    app.choose('green');
    assert.equal(app.storage.get('mulse.theme'), 'green');
    app.system(false);
    assert.equal(app.theme(), 'green');
    app.choose('system');
    assert.equal(app.theme(), 'light');
    assert.equal(app.storage.has('mulse.theme'), false);
    app.system(true);
    assert.equal(app.theme(), 'dark');
    assert.equal(app.selected(), 'system');
});

test('restores and selects every supported theme', () => {
    for (const theme of themes) {
        const restored = setup({ saved: theme, dark: true });
        assert.equal(restored.theme(), theme);
        assert.equal(restored.selected(), theme);
        const app = setup();
        app.choose(theme);
        assert.equal(app.theme(), theme);
        assert.equal(app.selected(), theme);
        assert.equal(app.storage.get('mulse.theme'), theme);
    }
});

test('ignores invalid saved themes, selections, and unrelated changes', () => {
    const app = setup({ saved: 'invalid', dark: true });
    app.unrelated();
    app.choose('invalid');
    assert.equal(app.theme(), 'dark');
    assert.equal(app.selected(), 'system');
    app.system(false);
    assert.equal(app.theme(), 'light');
});

test('keeps theme controls working and reports unavailable storage', () => {
    const app = setup({ blocked: true });
    assert.equal(app.warnings.length, 1);
    app.choose('blue');
    assert.equal(app.theme(), 'blue');
    app.choose('system');
    assert.equal(app.theme(), 'light');
    assert.equal(app.warnings.length, 3);
});

test('synchronizes other tabs and returns to the system preference when cleared', () => {
    const app = setup({ saved: 'dark' });
    app.events['window:storage']({ key: 'unrelated', newValue: 'light' });
    assert.equal(app.theme(), 'dark');
    for (const theme of themes) {
        app.events['window:storage']({ key: 'mulse.theme', newValue: theme });
        assert.equal(app.theme(), theme);
        assert.equal(app.selected(), theme);
    }
    app.events['window:storage']({ key: null, newValue: null });
    app.system(true);
    assert.equal(app.theme(), 'dark');
    assert.equal(app.selected(), 'system');
    app.events['window:storage']({ key: 'mulse.theme', newValue: 'invalid' });
    assert.equal(app.selected(), 'system');
});

test('selector options and palette definitions cover all supported themes', () => {
    const markup = readFileSync(path.join(__dirname, '..', 'Mulse.Ui', 'Components', 'Layout', 'MainLayout.razor'), 'utf8');
    const css = readFileSync(path.join(__dirname, '..', 'Mulse.Ui', 'wwwroot', 'css', 'shared.css'), 'utf8');
    for (const theme of ['system', ...themes]) {
        assert.match(markup, new RegExp(`<option value="${theme}">`));
        if (theme !== 'system' && theme !== 'light') {
            assert.ok(css.includes(`:root[data-theme="${theme}"]`), `Missing ${theme} palette`);
        }
    }
});

test('high contrast palette maintains at least 7:1 for core text and status colors', () => {
    const css = readFileSync(path.join(__dirname, '..', 'Mulse.Ui', 'wwwroot', 'css', 'shared.css'), 'utf8');
    const block = css.match(/:root\[data-theme="high-contrast"\]\s*\{([^}]+)\}/)[1];
    const colors = Object.fromEntries([...block.matchAll(/--([\w-]+):\s*(#[\da-f]{6})\s*;/gi)].map(match => [match[1], match[2]]));
    function luminance(hex) {
        const channels = hex.slice(1).match(/../g).map(channel => parseInt(channel, 16) / 255)
            .map(channel => channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4);
        return 0.2126 * channels[0] + 0.7152 * channels[1] + 0.0722 * channels[2];
    }
    const pairs = [
        ...['surface-page', 'surface-panel', 'surface-card', 'surface-input', 'surface-preview',
            'node-fetch', 'node-parse', 'node-augment', 'node-render', 'node-deliver']
            .map(background => ['text-primary', background]),
        ['text-secondary', 'surface-panel'], ['text-muted', 'surface-panel'],
        ['accent-ink', 'accent'], ['accent-soft-ink', 'accent-soft'],
        ['success-text', 'success-bg'], ['error-text', 'error-bg'], ['warning-text', 'warning-bg']
    ];
    for (const [foreground, background] of pairs) {
        assert.ok(colors[foreground] && colors[background], `Missing ${foreground} or ${background}`);
        const values = [luminance(colors[foreground]), luminance(colors[background])].sort((a, b) => b - a);
        const ratio = (values[0] + 0.05) / (values[1] + 0.05);
        assert.ok(ratio >= 7, `${foreground} on ${background}: ${ratio.toFixed(2)}:1`);
    }
});
