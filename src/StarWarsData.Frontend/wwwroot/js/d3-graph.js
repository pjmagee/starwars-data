// D3.js unified graph renderer — force-directed (default), hierarchical tree, and path layouts
// Supports in-place node expansion, navigation history, fullscreen
// Tree layout: infers hierarchy from BFS depth — works with any edge labels
// Path layout: horizontal left-to-right chain for shortest-path results

const TYPE_COLORS = {
    Character: '#7e6fff',
    Organization: '#ff6f91',
    CelestialBody: '#4ecdc4',
    Planet: '#4ecdc4',
    System: '#3dc1d3',
    Sector: '#2d98da',
    Region: '#1e90ff',
    Species: '#ffd93d',
    Starship: '#6bcb77',
    StarshipClass: '#6bcb77',
    Vehicle: '#6bcb77',
    Battle: '#ff6b6b',
    War: '#ff4757',
    Campaign: '#ff6348',
    Weapon: '#ff9f43',
    Droid: '#a29bfe',
    DroidSeries: '#a29bfe',
    Event: '#fd79a8',
    Food: '#fdcb6e',
    ForcePower: '#a29bfe',
    Government: '#e056fd',
    Military_unit: '#7bed9f',
    Fleet: '#70a1ff',
    City: '#ffa502',
    Structure: '#747d8c',
    Location: '#2ed573',
    Company: '#ff6348',
    IndividualShip: '#6bcb77',
};

function getTypeColor(type) {
    return TYPE_COLORS[type] || '#7a7a9e';
}

const WIKI_THUMB = (url) => {
    if (!url) return null;
    const base = url.split('/revision')[0];
    return base + '/revision/latest/scale-to-width-down/50';
};

// State per graph container. The Ask page can show several graphs in one conversation, and
// each GraphViewer's controls (zoom, year slider, search) must act on its own graph only.
const _graphs = new Map();

// ── Declutter thresholds ──
// A graph with more edges than this shows edge labels only for the hovered or selected
// node's edges, or once zoomed in past EDGE_LABEL_ZOOM. Hovering a hub with more edges than
// this highlights its edges without labelling them (they would pile up around the hub).
const DENSE_EDGES = 20;
// A graph with more nodes than this shows type badges only when zoomed in past TYPE_BADGE_ZOOM
// (or for the root and the hovered/selected node).
const DENSE_NODES = 40;
const EDGE_LABEL_ZOOM = 1.6;
const TYPE_BADGE_ZOOM = 1.3;
// Node names keep at least this on-screen size when zoomed out, down to MIN_TEXT_SCALE.
const MIN_TEXT_SCALE = 0.6;
// Same-label edges from one hub get their labels staggered along the edge, never past it.
const LABEL_OFFSETS = [0, 0.12, -0.12, 0.22, -0.22];

const edgeKey = d => `${d.source.id ?? d.source}-${d.target.id ?? d.target}-${d.label}`;
const srcId = d => d.source.id ?? d.source;
const tgtId = d => d.target.id ?? d.target;
const hasPos = n => n != null && typeof n === 'object' && Number.isFinite(n.x) && Number.isFinite(n.y);

/**
 * Render a force-directed graph into the given container element.
 * Supports incremental expansion via expandNode().
 */
export function renderForceGraph(containerId, data, dotnetRef) {
    const container = document.getElementById(containerId);
    if (!container) return;

    // Re-render: stop the previous simulation so it doesn't keep ticking detached elements.
    _graphs.get(containerId)?.simulation?.stop();

    // Clear previous using DOM methods (safe)
    while (container.firstChild) container.removeChild(container.firstChild);

    const width = container.clientWidth || 900;
    const height = container.clientHeight || 650;

    const svg = d3.select(container)
        .append('svg')
        .attr('width', '100%')
        .attr('height', '100%')
        .attr('viewBox', [0, 0, width, height]);

    const arrowId = `arrow-${containerId}`;
    const defs = svg.append('defs');
    defs.append('marker')
        .attr('id', arrowId)
        .attr('viewBox', '0 -5 10 10')
        .attr('refX', 36).attr('refY', 0)
        .attr('markerWidth', 8).attr('markerHeight', 8)
        .attr('orient', 'auto')
        .append('path')
        .attr('d', 'M0,-5L10,0L0,5')
        .attr('fill', '#5a5a8a');

    const zoomGroup = svg.append('g');
    const linkGroup = zoomGroup.append('g').attr('class', 'links');
    const labelGroup = zoomGroup.append('g').attr('class', 'edge-labels');
    const nodeGroup = zoomGroup.append('g').attr('class', 'nodes');

    const isTreeLayout = data.layoutMode === 'tree';
    const isPathLayout = data.layoutMode === 'path';

    const state = {
        containerId, container, svg, defs, arrowId, zoomGroup, linkGroup, labelGroup, nodeGroup,
        simulation: null, nodeMap: new Map(), edgeSet: new Set(), nodesData: [], linksData: [], dotnetRef,
        width, height, currentRootId: data.rootId, isTreeLayout, isPathLayout,
        // Width of the settings overlay covering the canvas's left edge; fit into the rest.
        insetLeft: Math.max(0, Math.min(data.insetLeft || 0, width / 2)),
        k: 1, zoomBucket: '', userZoomed: false,
        focusSet: null, year: null, yearActive: null, search: '', hoverId: null, selectedId: null,
    };
    _graphs.set(containerId, state);

    state.zoomBehavior = d3.zoom()
        .scaleExtent([0.1, 6])
        .on('zoom', (event) => {
            zoomGroup.attr('transform', event.transform);
            if (event.sourceEvent) state.userZoomed = true;
            state.k = event.transform.k;
            // Only restyle labels when the zoom crosses a declutter threshold.
            const bucket = zoomBucket(state.k);
            if (bucket !== state.zoomBucket) {
                state.zoomBucket = bucket;
                applyVisibility(state);
            }
        });
    svg.call(state.zoomBehavior);
    svg.on('click', () => {
        if (state.selectedId == null) return;
        state.selectedId = null;
        applyVisibility(state);
    });

    addData(state, data, true);

    if (isTreeLayout) {
        resolveLinks(state);
        computeBfsDepths(state.nodesData, state.linksData, data.rootId);
        layoutTreePositions(state.nodesData, width, height);
    } else if (isPathLayout) {
        resolveLinks(state);
        computeBfsDepths(state.nodesData, state.linksData, data.rootId);
        layoutPathPositions(state.nodesData, width, height);
    } else {
        const dense = state.nodesData.length > DENSE_NODES;
        state.simulation = d3.forceSimulation(state.nodesData)
            .force('link', d3.forceLink(state.linksData).id(d => d.id).distance(dense ? 150 : 220).strength(0.2))
            .force('charge', d3.forceManyBody().strength(dense ? -420 : -600).distanceMax(800))
            .force('center', d3.forceCenter(width / 2, height / 2).strength(0.03))
            .force('collision', d3.forceCollide().radius(dense ? 58 : 80))
            .force('x', d3.forceX(width / 2).strength(dense ? 0.04 : 0.02))
            .force('y', d3.forceY(height / 2).strength(dense ? 0.04 : 0.02))
            .stop();
        state.simulation.on('tick', () => tick(state));
        state.simulation.on('end', () => applyVisibility(state));
    }

    updateVisuals(state);

    if (isTreeLayout) {
        drawTreeEdges(state);
    }

    if (state.simulation) {
        // Settle the layout before the first paint so the opening view is the finished
        // layout fitted to the canvas, not a burst of nodes that drifts off-screen.
        state.simulation.stop();
        const n = Math.min(300, Math.ceil(Math.log(state.simulation.alphaMin()) / Math.log(1 - state.simulation.alphaDecay())));
        state.simulation.tick(n);
    }
    tick(state);
    applyVisibility(state);
    fitToScreen(containerId, false);
}

function addData(state, data, initial) {
    const { nodeMap, edgeSet, nodesData, linksData } = state;
    for (const n of data.nodes) {
        if (!nodeMap.has(n.id)) {
            const isRoot = initial && n.id === data.rootId;
            const node = { ...n, isRoot, expanded: isRoot };
            nodeMap.set(n.id, node);
            nodesData.push(node);
        }
    }
    for (const e of data.edges) {
        const key = `${e.fromId}-${e.toId}-${e.label}`;
        if (!edgeSet.has(key) && nodeMap.has(e.fromId) && nodeMap.has(e.toId)) {
            edgeSet.add(key);
            linksData.push({
                source: e.fromId, target: e.toId,
                label: e.label || '', weight: e.weight || 0.5,
                fromYear: e.fromYear ?? null, toYear: e.toYear ?? null,
            });
        }
    }
    rankNodes(state);
}

/** Point link source/target at node objects (forceLink does this itself for the force layout). */
function resolveLinks(state) {
    for (const link of state.linksData) {
        if (typeof link.source !== 'object') link.source = state.nodeMap.get(link.source) || link.source;
        if (typeof link.target !== 'object') link.target = state.nodeMap.get(link.target) || link.target;
    }
}

/** Degree rank (0 = best connected) decides which names survive on a dense, zoomed-out graph. */
function rankNodes(state) {
    const degree = new Map();
    for (const l of state.linksData) {
        degree.set(srcId(l), (degree.get(srcId(l)) || 0) + (l.weight || 0.5));
        degree.set(tgtId(l), (degree.get(tgtId(l)) || 0) + (l.weight || 0.5));
    }
    const sorted = [...state.nodesData].sort((a, b) =>
        (b.isRoot - a.isRoot) || ((degree.get(b.id) || 0) - (degree.get(a.id) || 0)) || (a.id - b.id));
    sorted.forEach((n, i) => { n._rank = i; });

    // Stagger same-label edges from one hub along the edge — always within the segment.
    const counts = new Map();
    for (const l of state.linksData) {
        const key = `${srcId(l)}-${l.label}`;
        const idx = counts.get(key) || 0;
        counts.set(key, idx + 1);
        l._labelPos = 0.5 + LABEL_OFFSETS[idx % LABEL_OFFSETS.length];
    }
}

function tick(state) {
    const { linkGroup, labelGroup, nodeGroup, isTreeLayout } = state;
    if (!isTreeLayout) {
        linkGroup.selectAll('line.edge')
            .attr('x1', d => d.source.x).attr('y1', d => d.source.y)
            .attr('x2', d => d.target.x).attr('y2', d => d.target.y);
        labelGroup.selectAll('text.edge-label')
            .attr('x', d => hasPos(d.source) && hasPos(d.target) ? d.source.x + (d.target.x - d.source.x) * d._labelPos : 0)
            .attr('y', d => hasPos(d.source) && hasPos(d.target) ? d.source.y + (d.target.y - d.source.y) * d._labelPos : 0);
    }
    nodeGroup.selectAll('g.node')
        .attr('transform', d => hasPos(d) ? `translate(${d.x},${d.y})` : null);
}

function drawTreeEdges(state) {
    const { linkGroup, labelGroup, linksData, nodeMap, arrowId } = state;
    // Elbow connectors replace straight lines in the tree layout.
    linkGroup.selectAll('*').remove();
    labelGroup.selectAll('*').remove();
    const end = (v) => typeof v === 'object' ? v : nodeMap.get(v);

    linkGroup.selectAll('path.tree-edge')
        .data(linksData, edgeKey)
        .enter()
        .append('path')
        .attr('class', 'tree-edge')
        .attr('d', d => {
            const src = end(d.source), tgt = end(d.target);
            if (!hasPos(src) || !hasPos(tgt)) return null;
            const midY = (src.y + tgt.y) / 2;
            return `M${src.x},${src.y + 30} L${src.x},${midY} L${tgt.x},${midY} L${tgt.x},${tgt.y - 30}`;
        })
        .attr('fill', 'none')
        .attr('stroke', '#3a3a6a')
        .attr('stroke-width', 1.5)
        .attr('stroke-opacity', 0.6)
        .attr('marker-end', `url(#${arrowId})`);

    // Edge labels sit above each target node
    labelGroup.selectAll('text.tree-label')
        .data(linksData, edgeKey)
        .enter()
        .append('text')
        .attr('class', 'tree-label')
        .attr('x', d => end(d.target)?.x ?? 0)
        .attr('y', d => (end(d.target)?.y ?? 0) - 42)
        .text(d => formatLabel(d.label))
        .attr('font-size', '9px')
        .attr('fill', '#8a8ab0')
        .attr('text-anchor', 'middle')
        .style('pointer-events', 'none');
}

function updateVisuals(state) {
    const { linkGroup, labelGroup, nodeGroup, simulation, linksData, nodesData, defs, dotnetRef, arrowId, containerId } = state;
    const isTree = state.isTreeLayout;
    const isPath = state.isPathLayout;

    if (!isTree) {
        // Links
        const link = linkGroup.selectAll('line.edge').data(linksData, edgeKey);
        link.exit().remove();
        link.enter().append('line')
            .attr('class', 'edge')
            .attr('stroke', '#3a3a6a')
            .attr('stroke-width', d => 1 + (d.weight || 0.5))
            .attr('marker-end', `url(#${arrowId})`);

        // Edge labels: bound to the link objects themselves (not copies), so their endpoints
        // are always the positioned node objects, and removed together with their edge.
        const edgeLabel = labelGroup.selectAll('text.edge-label').data(linksData, edgeKey);
        edgeLabel.exit().remove();
        edgeLabel.enter().append('text')
            .attr('class', 'edge-label')
            .text(d => formatLabel(d.label))
            .attr('font-size', '11px')
            .attr('fill', '#8a8ab0')
            .attr('text-anchor', 'middle')
            .attr('dy', -6)
            .style('pointer-events', 'none')
            .style('user-select', 'none');
    }

    // Nodes
    const node = nodeGroup.selectAll('g.node').data(nodesData, d => d.id);
    node.exit().remove();

    let dragMoved = false;
    let dragStartX = 0, dragStartY = 0;
    const DRAG_THRESHOLD = 5;

    const enter = node.enter().append('g')
        .attr('class', 'node')
        .attr('cursor', 'pointer');

    // Native tooltip: the full name, even when the label is hidden or truncated.
    enter.append('title').text(d => d.type ? `${d.name} (${formatType(d.type)})` : d.name);

    // Only enable drag for force layout (not tree or path — those have fixed positions)
    if (!isTree && !isPath) {
        enter.call(d3.drag()
            .on('start', (event, d) => {
                dragMoved = false;
                dragStartX = event.x;
                dragStartY = event.y;
                if (!event.active && simulation) simulation.alphaTarget(0.1).restart();
                d.fx = d.x; d.fy = d.y;
            })
            .on('drag', (event, d) => {
                const dx = event.x - dragStartX;
                const dy = event.y - dragStartY;
                if (Math.sqrt(dx * dx + dy * dy) > DRAG_THRESHOLD) {
                    dragMoved = true;
                    d3.select(event.currentTarget).attr('cursor', 'grabbing');
                }
                if (dragMoved) {
                    d.fx = event.x; d.fy = event.y;
                }
            })
            .on('end', (event, d) => {
                if (!event.active && simulation) simulation.alphaTarget(0);
                d.fx = null; d.fy = null;
                d3.select(event.currentTarget).attr('cursor', 'pointer');
            }));
    }

    // Hover: reveal this node's name and its edges' labels on a decluttered graph
    enter.on('mouseenter', (event, d) => { state.hoverId = d.id; applyVisibility(state); });
    enter.on('mouseleave', (event, d) => {
        if (state.hoverId === d.id) { state.hoverId = null; applyVisibility(state); }
    });

    // Single click: info panel
    enter.on('click', (event, d) => {
        if (dragMoved) return;
        event.stopPropagation();
        state.selectedId = d.id;
        applyVisibility(state);
        if (dotnetRef) dotnetRef.invokeMethodAsync('OnNodeClicked', d.id, d.name, d.type);
    });

    // Double click: expand in-place
    enter.on('dblclick', (event, d) => {
        event.stopPropagation();
        event.preventDefault();
        if (dotnetRef) {
            d.expanded = true;
            dotnetRef.invokeMethodAsync('OnNodeExpand', d.id, d.name);
        }
    });

    // Circle
    enter.append('circle')
        .attr('r', d => d.isRoot ? 32 : 26)
        .attr('fill', '#1e1e38');

    // Image or fallback
    enter.each(function (d) {
        const g = d3.select(this);
        const r = d.isRoot ? 26 : 20;
        const thumbUrl = WIKI_THUMB(d.imageUrl);
        if (thumbUrl) {
            const clipId = `clip-${containerId}-${d.id}`;
            defs.append('clipPath').attr('id', clipId)
                .append('circle').attr('r', r);
            g.append('image')
                .attr('xlink:href', thumbUrl)
                .attr('x', -r).attr('y', -r)
                .attr('width', r * 2).attr('height', r * 2)
                .attr('clip-path', `url(#${clipId})`)
                .attr('preserveAspectRatio', 'xMidYMid slice')
                .on('error', function () {
                    d3.select(this).remove();
                    g.insert('text', 'text.node-name').attr('text-anchor', 'middle').attr('dy', '0.35em')
                        .attr('fill', '#555580').attr('font-size', '22px').text(getTypeIcon(d.type));
                });
        } else {
            g.append('text').attr('text-anchor', 'middle').attr('dy', '0.35em')
                .attr('fill', '#555580').attr('font-size', '20px').text(getTypeIcon(d.type));
        }
    });

    // Name label
    enter.append('text')
        .attr('class', 'node-name')
        .attr('text-anchor', 'middle')
        .attr('fill', d => d.isRoot ? '#ffd866' : '#e0e0f0')
        .attr('font-weight', d => d.isRoot ? '700' : '500')
        .attr('paint-order', 'stroke')
        .attr('stroke', '#16162e').attr('stroke-width', 3).attr('stroke-linejoin', 'round')
        .style('pointer-events', 'none').style('user-select', 'none')
        .text(d => truncate(d.name, 24));

    // Type badge
    enter.append('text')
        .attr('class', 'node-type')
        .attr('text-anchor', 'middle')
        .attr('fill', d => getTypeColor(d.type))
        .style('pointer-events', 'none').style('user-select', 'none')
        .text(d => formatType(d.type));

    // Expand indicator (+) for unexpanded nodes
    enter.filter(d => !d.expanded && !d.isRoot)
        .append('text')
        .attr('class', 'expand-hint')
        .attr('x', 18).attr('y', -14)
        .attr('fill', '#ffd866').attr('font-size', '16px').attr('font-weight', '700')
        .style('pointer-events', 'none')
        .text('+');

    // Root may have changed on expand: restyle every circle/name, not just entering ones.
    nodeGroup.selectAll('g.node circle')
        .attr('r', d => d.isRoot ? 32 : 26);

    applyVisibility(state);

    // Restart simulation (force layout only)
    if (simulation) {
        simulation.nodes(nodesData);
        simulation.force('link').links(linksData);
    }
}

function zoomBucket(k) {
    const s = Math.max(MIN_TEXT_SCALE, Math.min(1, k)).toFixed(2);
    // Name collisions depend on the zoom level, so re-run them every ~10% of zoom change.
    return `${k >= TYPE_BADGE_ZOOM}|${k >= EDGE_LABEL_ZOOM}|${s}|${Math.round(Math.log(k) / Math.log(1.1))}`;
}

/**
 * Single source of truth for what is shown. Combines the expand focus, the year filter,
 * the node search, hover/selection and the zoom-dependent declutter rules. An edge label is
 * shown only while its edge is shown and both endpoints are positioned, so a label can never
 * float on its own.
 */
function applyVisibility(state) {
    const { nodeGroup, linkGroup, labelGroup, focusSet, yearActive, isTreeLayout, linksData, nodesData, k } = state;
    const search = (state.search || '').toLowerCase();
    const focusId = state.hoverId ?? state.selectedId;

    const nodeShown = id => !focusSet || focusSet.has(id);
    const nodeActive = id => !yearActive || yearActive.nodes.has(id);
    const edgeShown = d => nodeShown(srcId(d)) && nodeShown(tgtId(d));
    const edgeActive = d => !yearActive || yearActive.edges.has(edgeKey(d));
    const touchesFocus = d => focusId != null && (srcId(d) === focusId || tgtId(d) === focusId);
    const focusDegree = focusId == null ? 0 : linksData.filter(d => edgeShown(d) && touchesFocus(d)).length;
    const matches = d => !!search && !!d.name && d.name.toLowerCase().includes(search);

    const shownEdges = linksData.filter(edgeShown).length;
    const shownNodes = nodesData.filter(n => nodeShown(n.id)).length;
    const denseEdges = shownEdges > DENSE_EDGES;
    const denseNodes = shownNodes > DENSE_NODES;

    // Neighbours of the hovered/selected node keep their names too.
    const neighbourIds = new Set();
    if (focusId != null) {
        for (const l of linksData) {
            if (srcId(l) === focusId) neighbourIds.add(tgtId(l));
            if (tgtId(l) === focusId) neighbourIds.add(srcId(l));
        }
    }

    // Edges
    const edgeSel = isTreeLayout ? linkGroup.selectAll('path.tree-edge') : linkGroup.selectAll('line.edge');
    edgeSel
        .style('display', d => edgeShown(d) ? null : 'none')
        .attr('stroke', d => touchesFocus(d) ? '#7e6fff' : '#3a3a6a')
        .style('opacity', d => !edgeActive(d) ? 0.05 : (touchesFocus(d) ? 0.95 : 0.6));

    const labelSel = isTreeLayout ? labelGroup.selectAll('text.tree-label') : labelGroup.selectAll('text.edge-label');
    labelSel.style('display', d => {
        if (!edgeShown(d) || !edgeActive(d)) return 'none';
        if (!isTreeLayout && !(hasPos(d.source) && hasPos(d.target))) return 'none';
        if (denseEdges && k < EDGE_LABEL_ZOOM && !(touchesFocus(d) && focusDegree <= DENSE_EDGES)) return 'none';
        return null;
    });

    // Nodes
    const textScale = Math.max(MIN_TEXT_SCALE, Math.min(1, k)); // keep text legible when zoomed out
    nodeGroup.selectAll('g.node')
        .style('display', d => nodeShown(d.id) ? null : 'none')
        .style('opacity', d => search ? (matches(d) ? 1 : 0.15) : (nodeActive(d.id) ? 1 : 0.1));

    nodeGroup.selectAll('g.node circle')
        .attr('stroke', d => matches(d) ? '#ffd700' : d.id === state.selectedId ? '#ffffff' : (d.isRoot ? '#c8a832' : getTypeColor(d.type)))
        .attr('stroke-width', d => matches(d) || d.id === state.selectedId ? 5 : (d.isRoot ? 3 : 2));

    const r = d => d.isRoot ? 32 : 26;
    const showType = d => !denseNodes || d.isRoot || d.id === focusId || k >= TYPE_BADGE_ZOOM;

    // Name labels: place greedily in priority order (root, hovered/selected, search hits,
    // neighbours of the focus, then degree rank) and skip any that would overlap a name
    // already placed. Zooming in shrinks the text in graph units, so more names fit.
    const forced = d => d.isRoot || d.id === focusId || matches(d);
    const priority = d => forced(d) ? -1 : (neighbourIds.has(d.id) ? 0 : 1);
    const candidates = nodesData
        .filter(d => nodeShown(d.id) && hasPos(d))
        .sort((a, b) => (priority(a) - priority(b)) || (a._rank - b._rank));
    const nameFont = 13 / textScale;
    // Circles are obstacles too, so a name never runs underneath another node.
    const circles = candidates.map(d => ({ id: d.id, x0: d.x - r(d), x1: d.x + r(d), y0: d.y - r(d), y1: d.y + r(d) }));
    const placed = [];
    const namedIds = new Set();
    for (const d of candidates) {
        const w = Math.min(d.name?.length ?? 0, 24) * nameFont * 0.56 + 4;
        const h = nameFont * (showType(d) ? 2.3 : 1.3);
        const top = d.y + r(d) + 4;
        const box = { x0: d.x - w / 2, x1: d.x + w / 2, y0: top, y1: top + h };
        const hits = p => box.x0 < p.x1 && box.x1 > p.x0 && box.y0 < p.y1 && box.y1 > p.y0;
        if (!forced(d) && (placed.some(hits) || circles.some(c => c.id !== d.id && hits(c)))) continue;
        placed.push(box);
        namedIds.add(d.id);
    }
    // Nodes without a position yet (mid-expand) keep their name; the next pass sorts them out.
    const named = d => namedIds.has(d.id) || !hasPos(d);

    nodeGroup.selectAll('g.node text.node-name')
        .style('display', d => named(d) ? null : 'none')
        .attr('fill', d => d.isRoot ? '#ffd866' : '#e0e0f0')
        .attr('font-weight', d => d.isRoot ? '700' : '500')
        .attr('font-size', d => `${(d.isRoot ? 14 : 13) / textScale}px`)
        .attr('dy', d => r(d) + 16 / textScale);

    nodeGroup.selectAll('g.node text.node-type')
        .style('display', d => named(d) && showType(d) ? null : 'none')
        .attr('font-size', `${10 / textScale}px`)
        .attr('dy', d => r(d) + 29 / textScale);
}

/**
 * Expand a node in-place: replace the current view with this node's relationships.
 * Hides nodes not directly connected to the expanded node for a clean view.
 */
export function expandNode(containerId, data) {
    const state = _graphs.get(containerId);
    if (!state) return;
    const { nodeMap, nodesData, linksData, nodeGroup } = state;

    // Spawn new nodes next to the node being expanded, not at the origin.
    const anchor = nodeMap.get(data.rootId);
    for (const n of data.nodes) {
        if (!nodeMap.has(n.id) && anchor && hasPos(anchor)) {
            n.x = anchor.x + (Math.random() - 0.5) * 40;
            n.y = anchor.y + (Math.random() - 0.5) * 40;
        }
    }
    addData(state, data, false);

    // Mark expanded
    const focusId = data.rootId;
    const expandedNode = nodeMap.get(focusId);
    if (expandedNode) {
        expandedNode.expanded = true;
        expandedNode.isRoot = true;
        nodeGroup.selectAll('g.node')
            .filter(d => d.id === focusId)
            .selectAll('.expand-hint').remove();
    }

    // Focus: the expanded node and its direct neighbours
    const visibleIds = new Set([focusId]);
    for (const link of linksData) {
        if (srcId(link) === focusId) visibleIds.add(tgtId(link));
        if (tgtId(link) === focusId) visibleIds.add(srcId(link));
    }

    // Unmark old root
    for (const n of nodesData) {
        if (n.id !== focusId) n.isRoot = false;
    }
    rankNodes(state);

    state.focusSet = visibleIds;
    state.year = null;
    state.yearActive = null;

    if (state.isTreeLayout || state.isPathLayout) {
        resolveLinks(state);
        computeBfsDepths(nodesData, linksData, state.currentRootId);
        (state.isTreeLayout ? layoutTreePositions : layoutPathPositions)(nodesData, state.width, state.height);
        updateVisuals(state);
        if (state.isTreeLayout) drawTreeEdges(state);
        tick(state);
        applyVisibility(state);
    } else {
        updateVisuals(state);
        state.simulation.alpha(0.5).restart();
    }

    // Fit the focused neighbourhood once it has had a moment to move
    setTimeout(() => fitToScreen(containerId), 400);
}

/**
 * Show all nodes (remove focus filter).
 */
export function showAll(containerId) {
    const state = _graphs.get(containerId);
    if (!state) return;
    state.focusSet = null;
    applyVisibility(state);
}

/**
 * Filter graph visibility by year. Edges with temporal bounds outside the year are dimmed
 * (and their labels hidden); nodes only connected by such edges are dimmed too.
 * Pass null to show all.
 */
export function filterByYear(containerId, year) {
    const state = _graphs.get(containerId);
    if (!state) return;
    state.year = year ?? null;

    if (state.year === null) {
        state.yearActive = null;
    } else {
        const edges = new Set();
        const nodes = new Set();
        // Always show root
        if (state.currentRootId != null) nodes.add(state.currentRootId);
        for (const link of state.linksData) {
            const fromYear = link.fromYear ?? null;
            const toYear = link.toYear ?? null;
            // Edge is active if: no temporal data (always show) OR year is within [fromYear, toYear]
            const active = (fromYear === null) || (year >= fromYear && (toYear === null || year <= toYear));
            if (active) {
                edges.add(edgeKey(link));
                nodes.add(srcId(link));
                nodes.add(tgtId(link));
            }
        }
        state.yearActive = { edges, nodes };
    }
    applyVisibility(state);
}

/**
 * Highlight nodes whose name matches the search query (case-insensitive).
 * Matching nodes get a bright ring; non-matching nodes dim.
 * Pass empty string to clear. Returns the count of matching nodes.
 */
export function highlightNodes(containerId, query) {
    const state = _graphs.get(containerId);
    if (!state) return 0;
    state.search = query || '';
    applyVisibility(state);
    if (!state.search) return 0;
    const q = state.search.toLowerCase();
    return state.nodesData.filter(d => (!state.focusSet || state.focusSet.has(d.id)) && d.name && d.name.toLowerCase().includes(q)).length;
}

/**
 * Zoom so every visible (positioned, not focus-hidden) node and its label fits the canvas.
 */
export function fitToScreen(containerId, animate = true) {
    const state = _graphs.get(containerId);
    if (!state) return;
    const { svg, zoomBehavior, nodesData, width, height, focusSet, insetLeft } = state;
    const visible = nodesData.filter(d => hasPos(d) && (!focusSet || focusSet.has(d.id)));
    if (visible.length === 0) return;
    const xs = visible.map(d => d.x);
    const ys = visible.map(d => d.y);
    // Room for the circle plus the name/type labels under it and half a truncated name either side.
    const padX = 90, padTop = 50, padBottom = 80;
    const x0 = Math.min(...xs) - padX, x1 = Math.max(...xs) + padX;
    const y0 = Math.min(...ys) - padTop, y1 = Math.max(...ys) + padBottom;
    const availWidth = width - insetLeft;
    const scale = Math.min(availWidth / (x1 - x0), height / (y1 - y0), 1.5);
    const cx = (x0 + x1) / 2, cy = (y0 + y1) / 2;
    const transform = d3.zoomIdentity.translate(insetLeft + availWidth / 2, height / 2).scale(scale).translate(-cx, -cy);
    if (animate) svg.transition().duration(500).call(zoomBehavior.transform, transform);
    else svg.call(zoomBehavior.transform, transform);
}

export function zoomIn(containerId) {
    const state = _graphs.get(containerId);
    if (!state) return;
    state.svg.transition().duration(300).call(state.zoomBehavior.scaleBy, 1.3);
}

export function zoomOut(containerId) {
    const state = _graphs.get(containerId);
    if (!state) return;
    state.svg.transition().duration(300).call(state.zoomBehavior.scaleBy, 0.7);
}

export function getStats(containerId) {
    const state = _graphs.get(containerId);
    if (!state) return { nodes: 0, edges: 0 };
    return { nodes: state.nodesData.length, edges: state.linksData.length };
}

let _keyHandler = null;
let _keyContainerId = null;

export function registerKeyboardShortcuts(containerId, dotnetRef) {
    if (_keyHandler) document.removeEventListener('keydown', _keyHandler);
    _keyContainerId = containerId;
    _keyHandler = (e) => {
        // Don't capture when typing in inputs
        if (e.target.tagName === 'INPUT' || e.target.tagName === 'TEXTAREA' || e.target.isContentEditable) return;

        switch (e.key) {
            case 'Backspace':
                e.preventDefault();
                dotnetRef.invokeMethodAsync('OnKeyAction', 'back');
                break;
            case 'f': case 'F':
                if (!e.ctrlKey && !e.metaKey) {
                    dotnetRef.invokeMethodAsync('OnKeyAction', 'fullscreen');
                }
                break;
            case '+': case '=':
                zoomIn(containerId);
                break;
            case '-':
                zoomOut(containerId);
                break;
            case '0':
                fitToScreen(containerId);
                break;
            case 'Escape':
                dotnetRef.invokeMethodAsync('OnKeyAction', 'escape');
                break;
        }
    };
    document.addEventListener('keydown', _keyHandler);
}

export function unregisterKeyboardShortcuts(containerId) {
    if (containerId && containerId !== _keyContainerId) return;
    if (_keyHandler) {
        document.removeEventListener('keydown', _keyHandler);
        _keyHandler = null;
        _keyContainerId = null;
    }
}

export function destroyGraph(containerId) {
    unregisterKeyboardShortcuts(containerId);
    _graphs.get(containerId)?.simulation?.stop();
    _graphs.delete(containerId);
    const container = document.getElementById(containerId);
    if (container) {
        while (container.firstChild) container.removeChild(container.firstChild);
    }
}

/**
 * Compute BFS depths from root through edges.
 * Assigns _depth to each node (root=0, connections=1, etc.)
 */
function computeBfsDepths(nodes, links, rootId) {
    const adj = new Map();
    for (const n of nodes) adj.set(n.id, []);

    for (const link of links) {
        const srcId = link.source.id ?? link.source;
        const tgtId = link.target.id ?? link.target;
        if (adj.has(srcId)) adj.get(srcId).push(tgtId);
        if (adj.has(tgtId)) adj.get(tgtId).push(srcId);
    }

    const visited = new Set();
    const queue = [{ id: rootId, depth: 0 }];
    const depthMap = new Map();
    visited.add(rootId);
    depthMap.set(rootId, 0);

    while (queue.length > 0) {
        const { id, depth } = queue.shift();
        for (const neighbor of (adj.get(id) || [])) {
            if (!visited.has(neighbor)) {
                visited.add(neighbor);
                depthMap.set(neighbor, depth + 1);
                queue.push({ id: neighbor, depth: depth + 1 });
            }
        }
    }

    for (const n of nodes) {
        n._depth = depthMap.get(n.id) ?? 0;
    }
}

/**
 * Position nodes in rows by BFS depth for tree layout.
 */
function layoutTreePositions(nodes, width, height) {
    const ROW_HEIGHT = 180;
    const MIN_NODE_SPACING = 160;

    // Group by depth
    const byDepth = new Map();
    for (const n of nodes) {
        const d = n._depth ?? 0;
        if (!byDepth.has(d)) byDepth.set(d, []);
        byDepth.get(d).push(n);
    }

    const maxDepth = Math.max(...byDepth.keys(), 0);
    const totalHeight = (maxDepth + 1) * ROW_HEIGHT;
    const startY = Math.max(80, (height - totalHeight) / 2);

    for (const [depth, row] of byDepth) {
        const rowWidth = row.length * MIN_NODE_SPACING;
        const startX = (width - rowWidth) / 2 + MIN_NODE_SPACING / 2;

        row.forEach((n, i) => {
            n.x = startX + i * MIN_NODE_SPACING;
            n.y = startY + depth * ROW_HEIGHT;
            // Fix positions so force sim (if ever mixed) doesn't move them
            n.fx = n.x;
            n.fy = n.y;
        });
    }
}

/**
 * Position nodes in a horizontal chain by BFS depth for path layout.
 * Each depth gets one node, arranged left-to-right.
 */
function layoutPathPositions(nodes, width, height) {
    const NODE_SPACING = 220;
    const maxDepth = Math.max(...nodes.map(n => n._depth ?? 0), 0);
    const totalWidth = maxDepth * NODE_SPACING;
    const startX = (width - totalWidth) / 2;
    const centerY = height / 2;

    for (const n of nodes) {
        const depth = n._depth ?? 0;
        n.x = startX + depth * NODE_SPACING;
        n.y = centerY;
        n.fx = n.x;
        n.fy = n.y;
    }
}

function formatLabel(label) {
    if (!label) return '';
    return label.replace(/_/g, ' ');
}

function formatType(type) {
    if (!type) return '';
    return type.replace(/_/g, ' ').replace(/([a-z])([A-Z])/g, '$1 $2');
}

function truncate(str, max) {
    if (!str) return '';
    return str.length > max ? str.substring(0, max - 1) + '\u2026' : str;
}

function getTypeIcon(type) {
    const icons = {
        Character: '\u{1F464}', Organization: '\u{1F3E2}',
        CelestialBody: '\u{1F30D}', Planet: '\u{1F30D}',
        Species: '\u{1F9EC}', Starship: '\u{1F680}', StarshipClass: '\u{1F680}',
        Vehicle: '\u{1F680}', Battle: '\u2694\uFE0F', War: '\u2694\uFE0F',
        Weapon: '\u{1F5E1}', Droid: '\u{1F916}', Government: '\u{1F3DB}',
        City: '\u{1F3D9}', Company: '\u{1F3ED}', Fleet: '\u26F5',
    };
    return icons[type] || '\u25CF';
}
