// Flow canvas interactions: node dragging, canvas pan/zoom (via live SVG viewBox manipulation), and
// toolbox drag-to-add. The SVG's viewBox IS the pan/zoom "camera": panning and zooming mutate it
// directly for a responsive feel, and only report back to Blazor once per gesture (mirroring how node
// drags already only call back on release) so a mid-gesture Blazor re-render never causes a visual jump.
const NODE_WIDTH = 210;
const NODE_HEIGHT = 96;
const MIN_ZOOM_RATIO = 0.15;
const MAX_ZOOM_RATIO = 4;

let viewSyncTimer = null;

function readTranslate(group) {
    const transform = group.getAttribute('transform') || '';
    const match = /translate\(\s*(-?[\d.]+)[ ,]+(-?[\d.]+)\s*\)/.exec(transform);
    if (!match) {
        return { x: 0, y: 0 };
    }

    return { x: parseFloat(match[1]), y: parseFloat(match[2]) };
}

function toSvgPoint(svg, event) {
    const matrix = svg.getScreenCTM();
    if (!matrix) {
        return { x: event.clientX, y: event.clientY };
    }

    const point = new DOMPoint(event.clientX, event.clientY).matrixTransform(matrix.inverse());
    return { x: point.x, y: point.y };
}

function nodePosition(svg, nodeId) {
    const group = svg.querySelector(`.flow-node[data-node-id="${nodeId}"]`);
    return group ? readTranslate(group) : null;
}

function laneNodes(svg, lane) {
    return lane.dataset.laneMembers.split(' ').map(id => svg.querySelector(`.flow-node[data-node-id="${id}"]`)).filter(Boolean);
}

function updateSourceLanes(svg) {
    svg.querySelectorAll('.source-lane').forEach(lane => {
        const positions = laneNodes(svg, lane).map(readTranslate);
        if (!positions.length) return;
        const x = Math.min(...positions.map(point => point.x)) - 18;
        const y = Math.min(...positions.map(point => point.y)) - 38;
        const width = Math.max(...positions.map(point => point.x)) + NODE_WIDTH + 18 - x;
        const height = Math.max(...positions.map(point => point.y)) + NODE_HEIGHT + 18 - y;
        const body = lane.querySelector('.source-lane-body');
        body.setAttribute('x', x);
        body.setAttribute('y', y);
        body.setAttribute('width', width);
        body.setAttribute('height', height);
        const handle = lane.querySelector('.source-lane-handle');
        handle.setAttribute('x', x + 8);
        handle.setAttribute('y', y + 6);
        handle.setAttribute('width', width - 16);
        const label = lane.querySelector('.source-lane-label');
        label.setAttribute('x', x + 18);
        label.setAttribute('y', y + 6);
        label.setAttribute('width', width - 36);
    });
}

function updateEdges(svg, nodeId) {
    const edges = svg.querySelectorAll(`.flow-edge[data-edge-from="${nodeId}"], .flow-edge[data-edge-to="${nodeId}"]`);
    edges.forEach(edge => {
        const from = nodePosition(svg, edge.dataset.edgeFrom);
        const to = nodePosition(svg, edge.dataset.edgeTo);
        if (!from || !to) {
            return;
        }

        if (edge.dataset.edgeKind === 'dependency') {
            const x1 = from.x + (NODE_WIDTH / 2);
            const y1 = from.y + NODE_HEIGHT;
            const x2 = to.x + (NODE_WIDTH / 2);
            const y2 = to.y;
            const control = (y1 + y2) / 2;
            edge.setAttribute('d', `M ${x1} ${y1} C ${x1} ${control}, ${x2} ${control}, ${x2} ${y2}`);
            return;
        }

        const x1 = from.x + NODE_WIDTH;
        const y1 = from.y + (NODE_HEIGHT / 2);
        const x2 = to.x;
        const y2 = to.y + (NODE_HEIGHT / 2);
        const control = (x1 + x2) / 2;
        edge.setAttribute('d', `M ${x1} ${y1} C ${control} ${y1}, ${control} ${y2}, ${x2} ${y2}`);
    });
    updateRouteDecision(svg);
}

function updateRouteDecision(svg) {
    const graph = svg.querySelector('.route-decision-graph');
    if (!graph) return;
    const branches = [...graph.querySelectorAll('.route-branch')]
        .map(branch => ({ branch, position: nodePosition(svg, branch.dataset.routeRender) }))
        .filter(item => item.position);
    if (!branches.length) return;
    const x = Math.min(...branches.map(item => item.position.x)) - Number(graph.dataset.decisionGap) + 80;
    const minY = Math.min(...branches.map(item => item.position.y));
    const y = (minY + Math.max(...branches.map(item => item.position.y)) + NODE_HEIGHT) / 2;
    const radius = Number(graph.dataset.decisionRadius);
    const curve = (x1, y1, x2, y2) => {
        const control = (x1 + x2) / 2;
        return `M ${x1} ${y1} C ${control} ${y1}, ${control} ${y2}, ${x2} ${y2}`;
    };
    graph.querySelector('.route-decision').setAttribute('transform', `translate(${x}, ${y})`);
    const heading = graph.querySelector('.route-decision-heading');
    heading.setAttribute('x', x - 130);
    heading.setAttribute('y', minY - 82);
    for (const { branch, position } of branches) {
        branch.querySelector('.route-branch-edge').setAttribute('d', curve(x + radius, y, position.x, position.y + NODE_HEIGHT / 2));
        const label = branch.querySelector('.route-branch-label');
        label.setAttribute('x', position.x - 280);
        label.setAttribute('y', position.y + 4);
    }
    graph.querySelectorAll('.route-decision-input').forEach(edge => {
        const from = nodePosition(svg, edge.dataset.routeInput);
        if (from) edge.setAttribute('d', curve(from.x + NODE_WIDTH, from.y + NODE_HEIGHT / 2, x - radius, y));
    });
}

function suppressNextClick() {
    const handler = event => {
        event.stopPropagation();
        event.preventDefault();
        window.removeEventListener('click', handler, true);
    };

    window.addEventListener('click', handler, true);
}

function scheduleViewSync(svg, dotNetRef) {
    clearTimeout(viewSyncTimer);
    viewSyncTimer = setTimeout(() => {
        const vb = svg.viewBox.baseVal;
        dotNetRef.invokeMethodAsync('OnViewChanged', vb.x, vb.y, vb.width, vb.height);
    }, 150);
}

function applyZoom(svg, factor, focusClientX, focusClientY, state) {
    const vb = svg.viewBox.baseVal;
    const focusPoint = toSvgPoint(svg, { clientX: focusClientX, clientY: focusClientY });
    const naturalWidth = state?.natural?.w ?? vb.width;
    const minWidth = naturalWidth * MIN_ZOOM_RATIO;
    const maxWidth = naturalWidth * MAX_ZOOM_RATIO;
    const newWidth = Math.min(maxWidth, Math.max(minWidth, vb.width / factor));
    const scale = newWidth / vb.width;
    const newHeight = vb.height * scale;

    vb.x = focusPoint.x - ((focusPoint.x - vb.x) * scale);
    vb.y = focusPoint.y - ((focusPoint.y - vb.y) * scale);
    vb.width = newWidth;
    vb.height = newHeight;
}

export function initialize(svg, dotNetRef) {
    if (!svg || svg.__flowCanvas) {
        return;
    }

    const initialViewBox = svg.viewBox.baseVal;
    const state = {
        drag: null,
        natural: { w: initialViewBox.width, h: initialViewBox.height }
    };

    const onPointerDown = event => {
        if (state.drag || event.button !== 0 || event.target.closest('.node-remove') || event.target.closest('.node-port')
            || event.target.closest('.node-edit-steps') || event.target.closest('.route-branch-button') || event.target.closest('.route-decision')) {
            return;
        }

        const handle = event.target.closest('.source-lane-handle') || event.target.closest('.source-lane-caption');
        if (handle) {
            const lane = handle.closest('.source-lane');
            const members = laneNodes(svg, lane).map(group => ({ group, ...readTranslate(group) }));
            const pointer = toSvgPoint(svg, event);
            state.drag = { kind: 'lane', lane, members, pointerId: event.pointerId,
                startX: pointer.x, startY: pointer.y, dx: 0, dy: 0, moved: false };
            lane.classList.add('dragging');
            lane.setPointerCapture(event.pointerId);
            event.preventDefault();
            return;
        }

        const group = event.target.closest('.flow-node');
        if (group) {
            const pointer = toSvgPoint(svg, event);
            const origin = readTranslate(group);
            state.drag = {
                kind: 'node',
                group,
                id: group.dataset.nodeId,
                pointerId: event.pointerId,
                startX: pointer.x,
                startY: pointer.y,
                originX: origin.x,
                originY: origin.y,
                x: origin.x,
                y: origin.y,
                moved: false
            };
            group.classList.add('dragging');
            group.setPointerCapture(event.pointerId);
            event.preventDefault();
            return;
        }

        const vb = svg.viewBox.baseVal;
        const rect = svg.getBoundingClientRect();
        const matrix = svg.getScreenCTM();
        const origin = matrix ? toSvgPoint(svg, event) : null;
        const right = matrix ? toSvgPoint(svg, { clientX: event.clientX + 1, clientY: event.clientY }) : null;
        const down = matrix ? toSvgPoint(svg, { clientX: event.clientX, clientY: event.clientY + 1 }) : null;
        state.drag = {
            kind: 'pan',
            pointerId: event.pointerId,
            startClientX: event.clientX,
            startClientY: event.clientY,
            originX: vb.x,
            originY: vb.y,
            scaleX: origin ? right.x - origin.x : vb.width / rect.width,
            scaleY: origin ? down.y - origin.y : vb.height / rect.height,
            moved: false
        };
        svg.classList.add('panning');
        svg.setPointerCapture(event.pointerId);
        event.preventDefault();
    };

    const onPointerMove = event => {
        const drag = state.drag;
        if (!drag || drag.pointerId !== event.pointerId) {
            return;
        }

        if (drag.kind === 'lane') {
            const pointer = toSvgPoint(svg, event);
            drag.dx = Math.round(pointer.x - drag.startX);
            drag.dy = Math.round(pointer.y - drag.startY);
            if (Math.abs(drag.dx) > 2 || Math.abs(drag.dy) > 2) drag.moved = true;
            if (!drag.moved) return;
            for (const member of drag.members) {
                member.group.setAttribute('transform', `translate(${member.x + drag.dx}, ${member.y + drag.dy})`);
            }
            for (const member of drag.members) updateEdges(svg, member.group.dataset.nodeId);
            updateSourceLanes(svg);
        } else if (drag.kind === 'node') {
            const pointer = toSvgPoint(svg, event);
            const x = drag.originX + (pointer.x - drag.startX);
            const y = drag.originY + (pointer.y - drag.startY);
            drag.x = x;
            drag.y = y;
            if (Math.abs(x - drag.originX) > 2 || Math.abs(y - drag.originY) > 2) {
                drag.moved = true;
            }

            drag.group.setAttribute('transform', `translate(${x}, ${y})`);
            updateEdges(svg, drag.id);
            updateSourceLanes(svg);
        } else {
            const dxScreen = event.clientX - drag.startClientX;
            const dyScreen = event.clientY - drag.startClientY;
            const vb = svg.viewBox.baseVal;
            vb.x = drag.originX - (dxScreen * drag.scaleX);
            vb.y = drag.originY - (dyScreen * drag.scaleY);
            if (Math.abs(dxScreen) > 2 || Math.abs(dyScreen) > 2) {
                drag.moved = true;
            }
        }

        event.preventDefault();
    };

    const endDrag = async event => {
        const drag = state.drag;
        if (!drag || drag.pointerId !== event.pointerId) {
            return;
        }

        state.drag = null;

        if (drag.kind === 'lane') {
            drag.lane.classList.remove('dragging');
            if (drag.lane.hasPointerCapture(event.pointerId)) drag.lane.releasePointerCapture(event.pointerId);
            if (!drag.moved) return;
            suppressNextClick();
            await dotNetRef.invokeMethodAsync('OnNodesMoved', drag.members.map(member => ({
                id: member.group.dataset.nodeId, x: member.x + drag.dx, y: member.y + drag.dy
            })));
        } else if (drag.kind === 'node') {
            drag.group.classList.remove('dragging');
            if (drag.group.hasPointerCapture(event.pointerId)) {
                drag.group.releasePointerCapture(event.pointerId);
            }

            if (!drag.moved) {
                return;
            }

            suppressNextClick();
            await dotNetRef.invokeMethodAsync('OnNodeMoved', drag.id, Math.round(drag.x), Math.round(drag.y));
        } else {
            svg.classList.remove('panning');
            if (svg.hasPointerCapture(event.pointerId)) {
                svg.releasePointerCapture(event.pointerId);
            }

            if (drag.moved) {
                suppressNextClick();
                scheduleViewSync(svg, dotNetRef);
            }
        }
    };

    const onWheel = event => {
        event.preventDefault();
        const factor = Math.exp(-event.deltaY * 0.0015);
        applyZoom(svg, factor, event.clientX, event.clientY, state);
        scheduleViewSync(svg, dotNetRef);
    };

    const connectionType = 'application/x-mulse-source-node';
    const onConnectionStart = event => {
        const port = event.target.closest('.output-port');
        if (!port) return;
        event.dataTransfer.setData(connectionType, port.closest('.flow-node').dataset.nodeId);
        event.dataTransfer.effectAllowed = 'link';
    };
    const acceptsConnection = event => event.target.closest('.input-port') && [...event.dataTransfer.types].includes(connectionType);
    const onConnectionOver = event => {
        if (!acceptsConnection(event)) return;
        event.preventDefault();
        event.dataTransfer.dropEffect = 'link';
    };
    const onConnectionDrop = event => {
        if (!acceptsConnection(event)) return;
        event.preventDefault();
        event.stopPropagation();
        const sourceId = event.dataTransfer.getData(connectionType);
        const targetId = event.target.closest('.flow-node').dataset.nodeId;
        return dotNetRef.invokeMethodAsync('OnSourceConnectionDrop', sourceId, targetId);
    };
    const onKeyDown = event => {
        if ((event.target.matches('.flow-node') || event.target.matches('.route-decision')) && (event.key === 'Enter' || event.key === ' ')) event.preventDefault();
    };

    svg.addEventListener('dragstart', onConnectionStart);
    svg.addEventListener('dragover', onConnectionOver);
    svg.addEventListener('drop', onConnectionDrop);
    svg.addEventListener('keydown', onKeyDown);
    svg.addEventListener('pointerdown', onPointerDown);
    svg.addEventListener('pointermove', onPointerMove);
    svg.addEventListener('pointerup', endDrag);
    svg.addEventListener('pointercancel', endDrag);
    svg.addEventListener('wheel', onWheel, { passive: false });

    svg.__flowCanvas = { onPointerDown, onPointerMove, endDrag, onWheel, onConnectionStart, onConnectionOver, onConnectionDrop, onKeyDown, state };
}

export function dispose(svg) {
    if (!svg || !svg.__flowCanvas) {
        return;
    }

    const handlers = svg.__flowCanvas;
    const drag = handlers.state.drag;
    if (drag?.kind === 'lane') {
        drag.lane.classList.remove('dragging');
        if (drag.lane.hasPointerCapture(drag.pointerId)) drag.lane.releasePointerCapture(drag.pointerId);
        for (const member of drag.members) member.group.setAttribute('transform', `translate(${member.x}, ${member.y})`);
        for (const member of drag.members) updateEdges(svg, member.group.dataset.nodeId);
        updateSourceLanes(svg);
        handlers.state.drag = null;
    }
    svg.removeEventListener('pointerdown', handlers.onPointerDown);
    svg.removeEventListener('pointermove', handlers.onPointerMove);
    svg.removeEventListener('pointerup', handlers.endDrag);
    svg.removeEventListener('pointercancel', handlers.endDrag);
    svg.removeEventListener('wheel', handlers.onWheel);
    svg.removeEventListener('dragstart', handlers.onConnectionStart);
    svg.removeEventListener('dragover', handlers.onConnectionOver);
    svg.removeEventListener('drop', handlers.onConnectionDrop);
    svg.removeEventListener('keydown', handlers.onKeyDown);
    delete svg.__flowCanvas;
}

/// Zooms centered on the canvas' current viewport center (used by toolbar +/- buttons).
export function zoomBy(svg, factor, dotNetRef) {
    if (!svg) {
        return;
    }

    const rect = svg.getBoundingClientRect();
    const surface = svg.closest('.canvas-surface')?.getBoundingClientRect() ?? rect;
    const left = Math.max(rect.left, surface.left), right = Math.min(rect.right, surface.right);
    const top = Math.max(rect.top, surface.top), bottom = Math.min(rect.bottom, surface.bottom);
    const state = svg.__flowCanvas?.state;
    applyZoom(svg, factor, (left + right) / 2, (top + bottom) / 2, state);

    if (dotNetRef) {
        const vb = svg.viewBox.baseVal;
        dotNetRef.invokeMethodAsync('OnViewChanged', vb.x, vb.y, vb.width, vb.height);
    }
}

// Custom pointer-based drag-and-drop from the toolbox onto the canvas (used instead of native HTML5
// DnD so the same pointer-capture approach used everywhere else in this file applies here too).
export function initializeToolbox(toolboxEl, canvasEl, dotNetRef) {
    if (!toolboxEl || toolboxEl.__toolboxDrag) {
        return;
    }

    let ghost = null;
    let dragging = null;

    const positionGhost = (x, y) => {
        if (ghost) {
            ghost.style.left = `${x + 14}px`;
            ghost.style.top = `${y + 14}px`;
        }
    };

    const onPointerDown = event => {
        if (event.button !== 0) {
            return;
        }

        const item = event.target.closest('[data-node-type]');
        if (!item) {
            return;
        }

        dragging = {
            nodeType: item.dataset.nodeType,
            pointerId: event.pointerId,
            startX: event.clientX,
            startY: event.clientY,
            moved: false
        };
        ghost = document.createElement('div');
        ghost.className = 'toolbox-ghost';
        ghost.textContent = item.dataset.nodeLabel || item.dataset.nodeType;
        document.body.appendChild(ghost);
        positionGhost(event.clientX, event.clientY);
        item.setPointerCapture(event.pointerId);
        event.preventDefault();
    };

    const onPointerMove = event => {
        if (!dragging || dragging.pointerId !== event.pointerId) {
            return;
        }

        if (Math.abs(event.clientX - dragging.startX) > 4 || Math.abs(event.clientY - dragging.startY) > 4) {
            dragging.moved = true;
        }

        positionGhost(event.clientX, event.clientY);
        const rect = canvasEl.getBoundingClientRect();
        const over = dragging.moved
            && event.clientX >= rect.left && event.clientX <= rect.right
            && event.clientY >= rect.top && event.clientY <= rect.bottom;
        canvasEl.classList.toggle('drop-target', over);
    };

    // Pointer capture keeps every pointer/click event targeted at the toolbox button regardless of
    // where the pointer is released, so a plain click (no movement) is left entirely to the button's
    // own @onclick handler; only an actual drag (movement past the threshold) triggers a canvas drop,
    // and that drop's resulting synthetic click is swallowed so the click handler doesn't also fire.
    const endDrag = async event => {
        if (!dragging || dragging.pointerId !== event.pointerId) {
            return;
        }

        const { nodeType, moved } = dragging;
        dragging = null;
        if (ghost) {
            ghost.remove();
            ghost = null;
        }
        canvasEl.classList.remove('drop-target');

        if (!moved) {
            return;
        }

        const rect = canvasEl.getBoundingClientRect();
        if (event.clientX >= rect.left && event.clientX <= rect.right
            && event.clientY >= rect.top && event.clientY <= rect.bottom) {
            suppressNextClick();
            const point = toSvgPoint(canvasEl, event);
            await dotNetRef.invokeMethodAsync('OnToolboxDrop', nodeType, point.x, point.y);
        } else {
            suppressNextClick();
        }
    };

    toolboxEl.addEventListener('pointerdown', onPointerDown);
    toolboxEl.addEventListener('pointermove', onPointerMove);
    toolboxEl.addEventListener('pointerup', endDrag);
    toolboxEl.addEventListener('pointercancel', endDrag);

    toolboxEl.__toolboxDrag = { onPointerDown, onPointerMove, endDrag };
}

export function disposeToolbox(toolboxEl) {
    if (!toolboxEl || !toolboxEl.__toolboxDrag) {
        return;
    }

    const handlers = toolboxEl.__toolboxDrag;
    toolboxEl.removeEventListener('pointerdown', handlers.onPointerDown);
    toolboxEl.removeEventListener('pointermove', handlers.onPointerMove);
    toolboxEl.removeEventListener('pointerup', handlers.endDrag);
    toolboxEl.removeEventListener('pointercancel', handlers.endDrag);
    delete toolboxEl.__toolboxDrag;
}

export function initializeFileDrop(svg, input, dotNetRef) {
    if (!svg || !input || svg.__fileDrop) return;
    const surface = svg.parentElement;
    const isFileDrag = event => Array.from(event.dataTransfer?.types ?? []).includes('Files');
    const onDragOver = event => {
        if (!isFileDrag(event)) return;
        event.preventDefault();
        event.dataTransfer.dropEffect = input.disabled ? 'none' : 'copy';
        svg.classList.toggle('drop-target', !input.disabled);
    };
    const onDragLeave = event => {
        if (!surface.contains(event.relatedTarget)) svg.classList.remove('drop-target');
    };
    const onDrop = event => {
        if (!isFileDrag(event)) return;
        event.preventDefault();
        event.stopPropagation();
        svg.classList.remove('drop-target');
        if (input.disabled) return;
        const files = event.dataTransfer.files;
        if (!files?.length) return;
        if (files.length > 10 || Array.from(files).some(file => file.size > 10 * 1024 * 1024)) {
            dotNetRef.invokeMethodAsync('OnFileDropError', 'Drop up to 10 files, each no larger than 10 MiB.');
            return;
        }
        // Forward native files to Blazor's streamed InputFile; don't send base64 through SignalR interop.
        input.files = files;
        input.dispatchEvent(new Event('change', { bubbles: true }));
    };
    surface.addEventListener('dragover', onDragOver);
    surface.addEventListener('dragleave', onDragLeave);
    surface.addEventListener('drop', onDrop);
    svg.__fileDrop = { surface, onDragOver, onDragLeave, onDrop };
}

export function disposeFileDrop(svg) {
    const handlers = svg?.__fileDrop;
    if (!handlers) return;
    handlers.surface.removeEventListener('dragover', handlers.onDragOver);
    handlers.surface.removeEventListener('dragleave', handlers.onDragLeave);
    handlers.surface.removeEventListener('drop', handlers.onDrop);
    svg.classList.remove('drop-target');
    delete svg.__fileDrop;
}

let historyShortcutHandler = null;

/// Ctrl/Cmd+Z undoes and Ctrl+Y or Ctrl/Cmd+Shift+Z redoes the designer draft. Fields keep their own native text undo,
/// so the shortcut is ignored while focus is in a text input, select, or editable element.
export function initializeHistoryShortcuts(dotNetRef) {
    disposeHistoryShortcuts();
    historyShortcutHandler = event => {
        if (!(event.ctrlKey || event.metaKey) || event.altKey) return;
        const target = event.target;
        if (target instanceof HTMLElement && (target.isContentEditable || target.closest('textarea, select, input:not([type=checkbox]):not([type=radio]):not([type=button]):not([type=submit]):not([type=range])'))) return;
        const key = event.key.toLowerCase();
        const action = key === 'z' ? (event.shiftKey ? 'redo' : 'undo') : key === 'y' && !event.shiftKey ? 'redo' : null;
        if (!action) return;
        event.preventDefault();
        dotNetRef.invokeMethodAsync('OnHistoryShortcut', action);
    };
    document.addEventListener('keydown', historyShortcutHandler);
}

export function disposeHistoryShortcuts() {
    if (!historyShortcutHandler) return;
    document.removeEventListener('keydown', historyShortcutHandler);
    historyShortcutHandler = null;
}
