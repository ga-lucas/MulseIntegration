const { test } = require('node:test');
const assert = require('node:assert/strict');
const { readFileSync, mkdirSync, rmSync, existsSync } = require('node:fs');
const path = require('node:path');
const { randomUUID } = require('node:crypto');

let playwrightPath;
try { playwrightPath = require.resolve('playwright'); } catch (error) {
    if (error.code !== 'MODULE_NOT_FOUND') throw error;
}
const chromium = playwrightPath ? require(playwrightPath).chromium : null;
const root = path.join(__dirname, '..');
const css = readFileSync(path.join(root, 'Mulse.Ui', 'Components', 'Pages', 'Designer.razor.css'), 'utf8');
const canvasScript = readFileSync(path.join(root, 'Mulse.Ui', 'wwwroot', 'js', 'flow-canvas.js'), 'utf8')
    .replaceAll('export function ', 'function ');

const browserAvailable = chromium && existsSync(chromium.executablePath());

test('narrow fitted canvas remains readable, scrollable and pannable; desktop remains fluid', { skip: !browserAvailable && 'Playwright Chromium is not installed' }, async () => {
    const work = path.join(root, 'session-state', `narrow-canvas-${randomUUID()}`);
    mkdirSync(work, { recursive: true });
    const previousTemp = process.env.TEMP, previousTmp = process.env.TMP, previousTmpdir = process.env.TMPDIR;
    process.env.TEMP = process.env.TMP = process.env.TMPDIR = work;
    let context;
    try {
        context = await chromium.launchPersistentContext(path.join(work, 'profile'), { headless: true, viewport: { width: 390, height: 844 } });
        const page = await context.newPage();
        await page.setContent(`<style>:root{--accent:#005fcc;--surface-panel:#fff;--surface-page:#fff;--text-primary:#111;--border-subtle:#888;--radius-sm:3px}body{margin:0}${css}</style>
            <div class="designer-shell"><div class="designer-surface"><div class="flow-workspace">
            <div class="canvas-surface"><div class="zoom-controls"><button>Fit</button></div>
            <svg class="flow-canvas" width="100%" height="100%" viewBox="0 0 2200 650">
            <foreignObject class="route-branch-label" x="1000" y="200" width="250" height="88">
            <button type="button" class="route-branch-button" aria-label="Edit conditions for Billing"><strong>Route 1: Billing</strong><span>Metadata TransportType Equals FILE</span></button>
            </foreignObject></svg></div></div></div></div>`);
        await page.addScriptTag({ content: `${canvasScript}\nwindow.initFixture = initialize; window.zoomFixture = zoomBy;` });
        await page.evaluate(() => {
            window.calls = [];
            const svg = document.querySelector('svg');
            window.initFixture(svg, { invokeMethodAsync: (...args) => window.calls.push(args) });
            document.querySelector('.route-branch-button').addEventListener('click', () => window.calls.push(['branch']));
        });
        const branch = page.getByRole('button', { name: 'Edit conditions for Billing' });
        const metrics = await branch.evaluate(el => {
            const rect = el.getBoundingClientRect(), surface = el.closest('.canvas-surface');
            return { scale: rect.width / 250, font: parseFloat(getComputedStyle(el).fontSize), scrollWidth: surface.scrollWidth, width: surface.clientWidth };
        });
        assert.ok(metrics.scrollWidth > metrics.width * 4, JSON.stringify(metrics));
        assert.ok(metrics.scale * metrics.font >= 9, JSON.stringify(metrics));
        await page.getByRole('button', { name: 'Fit' }).focus();
        await page.keyboard.press('Tab');
        assert.equal(await branch.evaluate(el => document.activeElement === el && getComputedStyle(el).outlineStyle !== 'none'), true);
        const controls = await page.locator('.zoom-controls').boundingBox();
        const viewport = await page.locator('.canvas-surface').boundingBox();
        assert.ok(controls.x >= viewport.x && controls.x + controls.width <= viewport.x + viewport.width);
        await page.keyboard.press('Enter');
        await page.keyboard.press('Space');
        await branch.click();
        assert.equal(await page.evaluate(() => window.calls.filter(call => call[0] === 'branch').length), 3);

        const svg = page.locator('svg');
        const surface = page.locator('.canvas-surface');
        await surface.evaluate(el => { el.scrollLeft = 0; });
        const before = await svg.evaluate(el => ({ x: el.viewBox.baseVal.x, scale: el.getScreenCTM().a }));
        const surfaceBox = await surface.boundingBox();
        await page.mouse.move(surfaceBox.x + 120, surfaceBox.y + 120);
        await page.mouse.down();
        await page.mouse.move(surfaceBox.x + 170, surfaceBox.y + 120, { steps: 3 });
        await page.mouse.up();
        const after = await svg.evaluate(el => el.viewBox.baseVal.x);
        assert.ok(Math.abs(after - (before.x - 50 / before.scale)) < 0.1, JSON.stringify({ before, after }));
        const centerWorld = () => svg.evaluate(el => {
            const rect = el.closest('.canvas-surface').getBoundingClientRect();
            return new DOMPoint((rect.left + rect.right) / 2, (rect.top + rect.bottom) / 2).matrixTransform(el.getScreenCTM().inverse()).x;
        });
        const widthBeforeZoom = await svg.evaluate(el => el.viewBox.baseVal.width);
        const focusBefore = await centerWorld();
        await page.evaluate(() => window.zoomFixture(document.querySelector('svg'), 1.25, { invokeMethodAsync() {} }));
        assert.ok(await svg.evaluate(el => el.viewBox.baseVal.width) < widthBeforeZoom);
        const focusAfter = await centerWorld();
        assert.ok(Math.abs(focusAfter - focusBefore) < 0.25, JSON.stringify({ focusBefore, focusAfter }));

        await page.setViewportSize({ width: 1280, height: 844 });
        assert.equal(await svg.evaluate(el => getComputedStyle(el).minWidth), '0px');
    } finally {
        if (context) await context.close();
        if (previousTemp === undefined) delete process.env.TEMP; else process.env.TEMP = previousTemp;
        if (previousTmp === undefined) delete process.env.TMP; else process.env.TMP = previousTmp;
        if (previousTmpdir === undefined) delete process.env.TMPDIR; else process.env.TMPDIR = previousTmpdir;
        rmSync(work, { recursive: true, force: true });
    }
});
