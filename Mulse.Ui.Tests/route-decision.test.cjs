const { test } = require('node:test');
const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const source = readFileSync(path.join(__dirname, '..', 'Mulse.Ui', 'wwwroot', 'js', 'flow-canvas.js'), 'utf8');

function element(dataset = {}, attributes = {}, parts = {}) {
    return {
        dataset, attributes,
        getAttribute: name => attributes[name],
        setAttribute: (name, value) => { attributes[name] = String(value); },
        querySelector: selector => parts[selector] ?? null
    };
}

function setup() {
    const context = vm.createContext({});
    vm.runInContext(source.replaceAll('export function ', 'function '), context);
    const nodes = {
        input: element({}, { transform: 'translate(580, 100)' }),
        first: element({}, { transform: 'translate(1330, 100)' }),
        second: element({}, { transform: 'translate(1330, 300)' })
    };
    const branches = ['first', 'second'].map(id => element({ routeRender: id }, {}, {
        '.route-branch-label': element(), '.route-branch-edge': element()
    }));
    const decision = element();
    const heading = element();
    const input = element({ routeInput: 'input' });
    const graph = element({ decisionGap: '480', decisionRadius: '28' }, {}, {
        '.route-decision': decision, '.route-decision-heading': heading
    });
    graph.querySelectorAll = selector => selector === '.route-branch' ? branches : [input];
    const svg = {
        querySelector: selector => selector === '.route-decision-graph' ? graph : nodes[/data-node-id="([^"]+)"/.exec(selector)?.[1]] ?? null,
        querySelectorAll: () => []
    };
    return { context, nodes, branches, decision, heading, input, svg };
}

test('decision, branch captions and arrows follow render nodes live, including negative positions', () => {
    const app = setup();
    app.context.updateEdges(app.svg, 'first');
    assert.equal(app.decision.attributes.transform, 'translate(930, 248)');
    assert.deepEqual(app.heading.attributes, { x: '800', y: '18' });
    assert.equal(app.input.attributes.d, 'M 790 148 C 846 148, 846 248, 902 248');
    assert.equal(app.branches[0].querySelector('.route-branch-edge').attributes.d, 'M 958 248 C 1144 248, 1144 148, 1330 148');
    assert.deepEqual(app.branches[1].querySelector('.route-branch-label').attributes, { x: '1050', y: '304' });
    app.nodes.first.attributes.transform = 'translate(-300, -200)';
    app.context.updateEdges(app.svg, 'first');
    assert.equal(app.decision.attributes.transform, 'translate(-700, 98)');
    assert.deepEqual(app.heading.attributes, { x: '-830', y: '-282' });
    assert.deepEqual(app.branches[0].querySelector('.route-branch-label').attributes, { x: '-580', y: '-196' });
    assert.equal(app.branches[1].querySelector('.route-branch-edge').attributes.d, 'M -672 98 C 329 98, 329 348, 1330 348');
});

test('upstream dragging updates decision input geometry without moving the decision or branch labels', () => {
    const app = setup();
    app.context.updateEdges(app.svg, 'input');
    app.nodes.input.attributes.transform = 'translate(630, 400)';
    app.context.updateEdges(app.svg, 'input');
    assert.equal(app.decision.attributes.transform, 'translate(930, 248)');
    assert.equal(app.input.attributes.d, 'M 840 448 C 871 448, 871 248, 902 248');
    assert.deepEqual(app.branches[0].querySelector('.route-branch-label').attributes, { x: '1050', y: '104' });
});

test('canvases without routing decisions retain ordinary edge updates', () => {
    const app = setup();
    app.svg.querySelector = () => null;
    assert.doesNotThrow(() => app.context.updateEdges(app.svg, 'input'));
});
