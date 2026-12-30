// Isolated Cytoscape.js module for Smart Campus Network Topology
// Keeps <div id="topology-canvas"> and <div id="home-topology-canvas"> outside Blazor DOM diffing.

window.SmartCampusTopology = (function () {
    const instances = {};
    const svgCache = {};

    const STATUS_COLORS = {
        Online: { border: '#34B37E', bg: '#16241F', bgLight: '#ECFDF3', badge: '#34B37E' },
        Warning: { border: '#D99429', bg: '#272015', bgLight: '#FFFBEB', badge: '#D99429' },
        Critical: { border: '#E05252', bg: '#2B181A', bgLight: '#FEF2F2', badge: '#E05252' },
        Suppressed: { border: '#E07B39', bg: '#2A1D16', bgLight: '#FFF7ED', badge: '#E07B39' },
        Maintenance: { border: '#4C8BF5', bg: '#182130', bgLight: '#EFF6FF', badge: '#4C8BF5' },
        Stale: { border: '#94A3B8', bg: '#1F242D', bgLight: '#F1F5F9', badge: '#94A3B8' },
        Unknown: { border: '#64748B', bg: '#1A1E25', bgLight: '#E2E8F0', badge: '#64748B' }
    };

    function prefersReducedMotion() {
        return typeof window.matchMedia === 'function'
            && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    }

    function invokeDotNet(dotNetRef, methodName, ...args) {
        if (!dotNetRef || typeof dotNetRef.invokeMethodAsync !== 'function') return;
        try {
            const p = dotNetRef.invokeMethodAsync(methodName, ...args);
            if (p && typeof p.catch === 'function') {
                p.catch(() => { /* Circuit disconnected or component disposed */ });
            }
        } catch {
            // Ignore synchronous teardown errors
        }
    }

    function encodeSvgDataUri(svg) {
        // UTF-8 safe base64 encoding
        const bytes = new TextEncoder().encode(svg);
        let bin = '';
        for (let i = 0; i < bytes.length; i++) {
            bin += String.fromCharCode(bytes[i]);
        }
        return 'data:image/svg+xml;base64,' + window.btoa(bin);
    }

    function getDeviceSvgDataUri(deviceType, color) {
        const safeColor = typeof color === 'string' && /^#[0-9a-fA-F]{3,8}$/.test(color) ? color : '#8B95A7';
        const safeType = typeof deviceType === 'string' ? deviceType : 'Switch';
        const cacheKey = `${safeType}|${safeColor}`;
        if (svgCache[cacheKey]) return svgCache[cacheKey];

        const icons = {
            Firewall: `<path d="M12 3l7 3v5c0 4.9-3 8.8-7 10-4-1.2-7-5.1-7-10V6l7-3z" fill="none" stroke="${safeColor}" stroke-width="2"/><path d="M9 12h6M12 9v6" stroke="${safeColor}" stroke-width="1.8"/>`,
            Router: `<rect x="3" y="11" width="18" height="8" rx="2" fill="none" stroke="${safeColor}" stroke-width="2"/><path d="M7 11V6M17 11V6M7 15h2M11 15h2M15 15h2" stroke="${safeColor}" stroke-width="2" stroke-linecap="round"/>`,
            Switch: `<rect x="2" y="7" width="20" height="10" rx="2" fill="none" stroke="${safeColor}" stroke-width="2"/><path d="M6 12h2M10 12h2M14 12h2M18 12h0.5" stroke="${safeColor}" stroke-width="2.2" stroke-linecap="round"/>`,
            AccessPoint: `<circle cx="12" cy="17" r="2" fill="${safeColor}"/><path d="M8.5 14a5 5 0 0 1 7 0M5.5 11a9 9 0 0 1 13 0" fill="none" stroke="${safeColor}" stroke-width="2" stroke-linecap="round"/>`,
            Server: `<rect x="4" y="3" width="16" height="7" rx="1.5" fill="none" stroke="${safeColor}" stroke-width="2"/><rect x="4" y="14" width="16" height="7" rx="1.5" fill="none" stroke="${safeColor}" stroke-width="2"/><circle cx="8" cy="6.5" r="1" fill="${safeColor}"/><circle cx="8" cy="17.5" r="1" fill="${safeColor}"/>`,
            Workstation: `<rect x="3" y="4" width="18" height="12" rx="2" fill="none" stroke="${safeColor}" stroke-width="2"/><path d="M8 20h8M12 16v4" stroke="${safeColor}" stroke-width="2" stroke-linecap="round"/>`,
            UPS: `<rect x="5" y="3" width="14" height="18" rx="2" fill="none" stroke="${safeColor}" stroke-width="2"/><path d="M13 7l-3 5h4l-3 5" fill="none" stroke="${safeColor}" stroke-width="2" stroke-linejoin="round"/>`,
            Printer: `<path d="M6 9V4h12v5M6 18H4a2 2 0 0 1-2-2v-5a2 2 0 0 1 2-2h16a2 2 0 0 1 2 2v5a2 2 0 0 1-2 2h-2" fill="none" stroke="${safeColor}" stroke-width="2"/><rect x="6" y="14" width="12" height="6" fill="none" stroke="${safeColor}" stroke-width="2"/>`
        };
        const path = icons[safeType] || icons.Switch;
        const svg = `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" width="44" height="44">${path}</svg>`;
        const uri = encodeSvgDataUri(svg);
        svgCache[cacheKey] = uri;
        return uri;
    }

    function buildNodeLabel(n) {
        const status = n.status || 'Unknown';
        const ip = n.ipAddress || '—';
        const subLine = status === 'Critical'
            ? 'Mất kết nối (Nguyên nhân gốc)'
            : status === 'Suppressed'
                ? 'Bị cô lập (BFS)'
                : status === 'Stale'
                    ? 'Dữ liệu quá hạn (Stale)'
                    : status === 'Unknown'
                        ? 'Chưa có dữ liệu'
                        : n.latestPingMs != null
                            ? `${ip} · ${n.latestPingMs} ms`
                            : ip;
        return `${n.assetCode || ''}\n${n.name || ''}\n${subLine}`;
    }

    function buildElements(graphData, isDark) {
        const elements = [];
        const nodes = Array.isArray(graphData?.nodes) ? graphData.nodes : [];
        const edges = Array.isArray(graphData?.edges) ? graphData.edges : [];
        const nodeIdSet = new Set();

        for (const n of nodes) {
            if (!n || n.id == null) continue;
            const id = 'd_' + n.id;
            nodeIdSet.add(id);
            const status = n.status || 'Unknown';
            const palette = STATUS_COLORS[status] || STATUS_COLORS.Unknown;
            const iconColor = isDark ? '#F8FAFC' : palette.border;

            elements.push({
                group: 'nodes',
                data: {
                    id,
                    deviceId: n.id,
                    label: buildNodeLabel(n),
                    status,
                    deviceType: n.deviceType || 'Switch',
                    isRoot: !!n.isRootGateway,
                    borderColor: palette.border,
                    bgColor: isDark ? palette.bg : palette.bgLight,
                    iconUrl: getDeviceSvgDataUri(n.deviceType, iconColor)
                },
                position: { x: Number.isFinite(n.posX) && n.posX !== 0 ? n.posX : 200, y: Number.isFinite(n.posY) && n.posY !== 0 ? n.posY : 200 },
                classes: status.toLowerCase() + (n.isRootGateway ? ' root-node' : '')
            });
        }

        for (const e of edges) {
            if (!e || e.id == null) continue;
            const src = 'd_' + e.source;
            const dst = 'd_' + e.target;
            // Prevent Cytoscape fatal error on orphan edges when filtering by location
            if (!nodeIdSet.has(src) || !nodeIdSet.has(dst)) continue;

            elements.push({
                group: 'edges',
                data: {
                    id: 'l_' + e.id,
                    linkId: e.id,
                    source: src,
                    target: dst,
                    label: e.label || '',
                    linkType: e.linkType || 'Ethernet',
                    status: e.status || 'Up'
                },
                classes: (e.status || 'Up').toLowerCase() + ' link-' + (e.linkType || 'Ethernet').toLowerCase()
            });
        }
        return elements;
    }

    function buildStyle(isDark) {
        const textColor = isDark ? '#EDF0F5' : '#14171D';
        const textBg = isDark ? 'rgba(24, 28, 34, 0.92)' : 'rgba(255, 255, 255, 0.94)';
        const edgeLabelBg = isDark ? '#181C22' : '#FFFFFF';
        const edgeLabelColor = isDark ? '#9AA3B2' : '#525B6B';

        return [
            {
                selector: 'node',
                style: {
                    'shape': 'round-rectangle',
                    'width': 64,
                    'height': 64,
                    'background-color': 'data(bgColor)',
                    'background-image': 'data(iconUrl)',
                    'background-width': '62%',
                    'background-height': '62%',
                    'border-width': 3,
                    'border-color': 'data(borderColor)',
                    'label': 'data(label)',
                    'text-valign': 'bottom',
                    'text-halign': 'center',
                    'text-margin-y': 8,
                    'text-wrap': 'wrap',
                    'font-family': 'Segoe UI Variable, Segoe UI, system-ui, sans-serif',
                    'font-size': 11,
                    'font-weight': 600,
                    'color': textColor,
                    'text-background-color': textBg,
                    'text-background-opacity': 1,
                    'text-background-padding': '4px',
                    'text-background-shape': 'roundrectangle',
                    'transition-property': 'border-width, border-color, background-color',
                    'transition-duration': prefersReducedMotion() ? '0s' : '0.25s'
                }
            },
            {
                selector: 'node.root-node',
                style: {
                    'width': 74,
                    'height': 74,
                    'border-width': 4
                }
            },
            {
                selector: 'node.critical',
                style: {
                    'border-width': 4,
                    'border-color': '#E05252',
                    'overlay-color': '#E05252',
                    'overlay-opacity': 0.20,
                    'overlay-padding': 10
                }
            },
            {
                selector: 'node.critical.pulse-on',
                style: {
                    'overlay-opacity': 0.36,
                    'overlay-padding': 16,
                    'border-width': 5
                }
            },
            {
                selector: 'node.suppressed',
                style: {
                    'border-style': 'dashed',
                    'border-width': 2.5,
                    'border-color': '#E07B39',
                    'opacity': 0.88
                }
            },
            {
                selector: 'node:selected',
                style: {
                    'overlay-color': isDark ? '#2EA8E6' : '#0369A1',
                    'overlay-opacity': 0.24,
                    'overlay-padding': 10
                }
            },
            {
                selector: 'edge',
                style: {
                    'width': 2,
                    'line-color': isDark ? '#2EA8E6' : '#0369A1',
                    'curve-style': 'bezier',
                    'label': 'data(label)',
                    'font-size': 10,
                    'font-family': 'Cascadia Mono, Consolas, monospace',
                    'color': edgeLabelColor,
                    'text-background-color': edgeLabelBg,
                    'text-background-opacity': 0.94,
                    'text-background-padding': '3px',
                    'text-background-shape': 'roundrectangle',
                    'text-border-width': 1,
                    'text-border-color': isDark ? 'rgba(237,240,245,0.12)' : 'rgba(20,23,29,0.14)',
                    'text-border-opacity': 1
                }
            },
            {
                selector: 'edge.link-fiber',
                style: {
                    'width': 3.5,
                    'line-color': isDark ? '#34B37E' : '#15803D'
                }
            },
            {
                selector: 'edge.link-wireless',
                style: {
                    'line-style': 'dotted',
                    'line-color': isDark ? '#9AA3B2' : '#596375'
                }
            },
            {
                selector: 'edge.down',
                style: {
                    'line-color': '#E05252',
                    'line-style': 'dashed',
                    'width': 2.5,
                    'color': isDark ? '#F28080' : '#991B1B',
                    'text-border-color': '#E05252'
                }
            },
            {
                selector: 'edge:selected',
                style: {
                    'width': 4,
                    'line-color': '#D99429'
                }
            }
        ];
    }

    function mountCytoscape(inst) {
        if (!inst || inst.disposed || inst.cy) return false;
        const container = inst.container;
        if (!container || !container.isConnected || container.clientWidth === 0 || container.clientHeight === 0) {
            return false;
        }

        const cy = cytoscape({
            container,
            elements: buildElements(inst.pendingData, inst.isDark),
            style: buildStyle(inst.isDark),
            layout: { name: 'preset' },
            minZoom: 0.35,
            maxZoom: 2.5,
            wheelSensitivity: 0.2,
            autoungrabify: !inst.canEdit
        });

        cy.on('tap', 'node', function (evt) {
            const devId = evt.target.data('deviceId');
            if (devId) invokeDotNet(inst.dotNetRef, 'OnNodeSelected', devId);
        });

        cy.on('tap', 'edge', function (evt) {
            const linkId = evt.target.data('linkId');
            if (linkId) invokeDotNet(inst.dotNetRef, 'OnEdgeSelected', linkId);
        });

        cy.on('dragfree', 'node', function (evt) {
            if (!inst.canEdit) return;
            const node = evt.target;
            const pos = node.position();
            invokeDotNet(inst.dotNetRef, 'OnNodePositionChanged', node.data('deviceId'), pos.x, pos.y);
        });

        // Efficient background processing: pause Critical-node pulse when tab is hidden,
        // container is skipped/off-screen, or user prefers reduced motion.
        let pulseState = false;
        let isSkipped = false;
        const reducedMotionQuery = typeof window.matchMedia === 'function'
            ? window.matchMedia('(prefers-reduced-motion: reduce)')
            : null;

        function shouldRunPulse() {
            if (inst.disposed || cy.destroyed()) return false;
            if (document.hidden || isSkipped) return false;
            if (reducedMotionQuery && reducedMotionQuery.matches) return false;
            return true;
        }

        function stopPulse() {
            if (inst.pulseTimer) {
                clearInterval(inst.pulseTimer);
                inst.pulseTimer = null;
            }
            if (!cy.destroyed()) cy.nodes('.critical').removeClass('pulse-on');
        }

        function syncPulseLoop() {
            if (shouldRunPulse()) {
                if (!inst.pulseTimer) {
                    inst.pulseTimer = setInterval(() => {
                        if (!shouldRunPulse()) {
                            syncPulseLoop();
                            return;
                        }
                        const critNodes = cy.nodes('.critical');
                        if (critNodes.length === 0) return;
                        pulseState = !pulseState;
                        if (pulseState) critNodes.addClass('pulse-on');
                        else critNodes.removeClass('pulse-on');
                    }, 700);
                }
            } else {
                stopPulse();
            }
        }

        inst.stopPulse = stopPulse;
        inst.onVisibilityChange = () => syncPulseLoop();
        document.addEventListener('visibilitychange', inst.onVisibilityChange);

        inst.reducedMotionQuery = reducedMotionQuery;
        inst.onReducedMotionChange = () => syncPulseLoop();
        if (reducedMotionQuery && typeof reducedMotionQuery.addEventListener === 'function') {
            reducedMotionQuery.addEventListener('change', inst.onReducedMotionChange);
        }

        if ('contentVisibility' in document.documentElement.style) {
            inst.onContentVisibilityChange = (event) => {
                isSkipped = Boolean(event.skipped);
                syncPulseLoop();
            };
            container.addEventListener('contentvisibilityautostatechange', inst.onContentVisibilityChange);
        } else if (typeof IntersectionObserver !== 'undefined') {
            inst.io = new IntersectionObserver((entries) => {
                for (const entry of entries) {
                    isSkipped = !entry.isIntersecting;
                    syncPulseLoop();
                }
            }, { rootMargin: '120px' });
            inst.io.observe(container);
        }

        syncPulseLoop();

        inst.cy = cy;
        cy.fit(undefined, 40);
        inst.initRaf = requestAnimationFrame(() => {
            inst.initRaf = 0;
            if (!inst.disposed && !cy.destroyed() && container.isConnected && container.clientWidth > 0 && container.clientHeight > 0) {
                cy.resize();
                cy.fit(undefined, 40);
            }
        });
        return true;
    }

    function init(containerId, graphData, dotNetRef, isDark, canEdit) {
        dispose(containerId);
        const container = document.getElementById(containerId);
        if (!container || !container.isConnected || typeof cytoscape === 'undefined') return false;

        const inst = {
            containerId,
            container,
            cy: null,
            dotNetRef,
            isDark: !!isDark,
            canEdit: !!canEdit,
            pendingData: graphData || { nodes: [], edges: [] },
            pulseTimer: null,
            stopPulse: null,
            onVisibilityChange: null,
            onContentVisibilityChange: null,
            reducedMotionQuery: null,
            onReducedMotionChange: null,
            io: null,
            ro: null,
            resizeRaf: 0,
            initRaf: 0,
            disposed: false
        };

        instances[containerId] = inst;

        if (typeof ResizeObserver !== 'undefined') {
            inst.ro = new ResizeObserver(() => {
                if (inst.disposed) return;
                if (!inst.container || !inst.container.isConnected) {
                    dispose(containerId);
                    return;
                }
                if (inst.container.clientWidth === 0 || inst.container.clientHeight === 0) return;

                if (!inst.cy) {
                    mountCytoscape(inst);
                    return;
                }

                if (inst.resizeRaf) cancelAnimationFrame(inst.resizeRaf);
                inst.resizeRaf = requestAnimationFrame(() => {
                    inst.resizeRaf = 0;
                    if (!inst.disposed && inst.cy && !inst.cy.destroyed() && inst.container.isConnected) {
                        inst.cy.resize();
                    }
                });
            });
            inst.ro.observe(container);
        }

        // Mount immediately when non-zero; otherwise ResizeObserver mounts as soon as container becomes visible
        if (container.clientWidth > 0 && container.clientHeight > 0) {
            mountCytoscape(inst);
        } else if (!inst.ro) {
            dispose(containerId);
            return false;
        }
        return true;
    }

    function updateDelta(containerId, graphData, isDark) {
        const inst = instances[containerId];
        if (!inst || inst.disposed) return;

        inst.pendingData = graphData || { nodes: [], edges: [] };
        const nextDark = !!isDark;

        if (!inst.cy) {
            inst.isDark = nextDark;
            mountCytoscape(inst);
            return;
        }
        if (inst.cy.destroyed()) return;

        const cy = inst.cy;
        if (inst.isDark !== nextDark) {
            inst.isDark = nextDark;
            cy.style(buildStyle(nextDark));
        }

        const nodes = Array.isArray(inst.pendingData.nodes) ? inst.pendingData.nodes : [];
        const edges = Array.isArray(inst.pendingData.edges) ? inst.pendingData.edges : [];
        const expectedNodeIds = new Set();
        const expectedEdgeIds = new Set();

        cy.batch(() => {
            for (const n of nodes) {
                if (!n || n.id == null) continue;
                const id = 'd_' + n.id;
                expectedNodeIds.add(id);
                const status = n.status || 'Unknown';
                const palette = STATUS_COLORS[status] || STATUS_COLORS.Unknown;
                const iconColor = nextDark ? '#F8FAFC' : palette.border;
                const label = buildNodeLabel(n);

                const existing = cy.getElementById(id);
                if (existing.length > 0) {
                    existing.data({
                        label,
                        status,
                        deviceType: n.deviceType || 'Switch',
                        borderColor: palette.border,
                        bgColor: nextDark ? palette.bg : palette.bgLight,
                        iconUrl: getDeviceSvgDataUri(n.deviceType, iconColor)
                    });
                    existing.classes(status.toLowerCase() + (n.isRootGateway ? ' root-node' : ''));
                } else {
                    cy.add({
                        group: 'nodes',
                        data: {
                            id,
                            deviceId: n.id,
                            label,
                            status,
                            deviceType: n.deviceType || 'Switch',
                            isRoot: !!n.isRootGateway,
                            borderColor: palette.border,
                            bgColor: nextDark ? palette.bg : palette.bgLight,
                            iconUrl: getDeviceSvgDataUri(n.deviceType, iconColor)
                        },
                        position: { x: Number.isFinite(n.posX) && n.posX !== 0 ? n.posX : 200, y: Number.isFinite(n.posY) && n.posY !== 0 ? n.posY : 200 },
                        classes: status.toLowerCase() + (n.isRootGateway ? ' root-node' : '')
                    });
                }
            }

            for (const e of edges) {
                if (!e || e.id == null) continue;
                const id = 'l_' + e.id;
                const src = 'd_' + e.source;
                const dst = 'd_' + e.target;
                if (cy.getElementById(src).length === 0 || cy.getElementById(dst).length === 0) continue;

                expectedEdgeIds.add(id);
                const existing = cy.getElementById(id);
                const cls = (e.status || 'Up').toLowerCase() + ' link-' + (e.linkType || 'Ethernet').toLowerCase();
                if (existing.length > 0) {
                    existing.data({ label: e.label || '', status: e.status || 'Up' });
                    existing.classes(cls);
                } else {
                    cy.add({
                        group: 'edges',
                        data: { id, linkId: e.id, source: src, target: dst, label: e.label || '', linkType: e.linkType || 'Ethernet', status: e.status || 'Up' },
                        classes: cls
                    });
                }
            }

            cy.edges().forEach(edge => { if (!expectedEdgeIds.has(edge.id())) cy.remove(edge); });
            cy.nodes().forEach(node => { if (!expectedNodeIds.has(node.id())) cy.remove(node); });
        });
    }

    function fit(containerId) {
        const inst = instances[containerId];
        if (inst && inst.cy && !inst.cy.destroyed()) inst.cy.fit(undefined, 48);
    }

    function zoom(containerId, factor) {
        const inst = instances[containerId];
        if (!inst || !inst.cy || inst.cy.destroyed()) return;
        const cy = inst.cy;
        cy.zoom({ level: cy.zoom() * factor, renderedPosition: { x: cy.width() / 2, y: cy.height() / 2 } });
    }

    function autoLayout(containerId) {
        const inst = instances[containerId];
        if (!inst || !inst.cy || inst.cy.destroyed()) return;
        const cy = inst.cy;
        const roots = cy.nodes('.root-node');
        const reduced = prefersReducedMotion();
        const layout = cy.layout({
            name: 'breadthfirst',
            directed: true,
            roots: roots.length > 0 ? roots : undefined,
            padding: 40,
            spacingFactor: 1.45,
            animate: !reduced,
            animationDuration: reduced ? 0 : 350
        });
        layout.one('layoutstop', () => {
            if (inst.disposed || cy.destroyed()) return;
            cy.fit(undefined, 40);
            if (inst.canEdit && inst.dotNetRef) {
                const updates = [];
                cy.nodes().forEach(node => {
                    const devId = node.data('deviceId');
                    const pos = node.position();
                    if (devId != null && Number.isFinite(pos.x) && Number.isFinite(pos.y)) {
                        updates.push({ deviceId: devId, x: pos.x, y: pos.y });
                    }
                });
                if (updates.length > 0) {
                    invokeDotNet(inst.dotNetRef, 'OnNodesPositionsChanged', updates);
                }
            }
        });
        layout.run();
    }

    function dispose(containerId) {
        const inst = instances[containerId];
        if (inst) {
            inst.disposed = true;
            if (inst.stopPulse) inst.stopPulse();
            if (inst.pulseTimer) {
                clearInterval(inst.pulseTimer);
                inst.pulseTimer = null;
            }
            if (inst.onVisibilityChange) document.removeEventListener('visibilitychange', inst.onVisibilityChange);
            if (inst.container && inst.onContentVisibilityChange) {
                inst.container.removeEventListener('contentvisibilityautostatechange', inst.onContentVisibilityChange);
            }
            if (inst.reducedMotionQuery && inst.onReducedMotionChange && typeof inst.reducedMotionQuery.removeEventListener === 'function') {
                inst.reducedMotionQuery.removeEventListener('change', inst.onReducedMotionChange);
            }
            if (inst.io) inst.io.disconnect();
            if (inst.resizeRaf) cancelAnimationFrame(inst.resizeRaf);
            if (inst.initRaf) cancelAnimationFrame(inst.initRaf);
            if (inst.ro) inst.ro.disconnect();
            if (inst.cy && !inst.cy.destroyed()) inst.cy.destroy();
            delete instances[containerId];
        }
    }

    return { init, updateDelta, fit, zoom, autoLayout, dispose };
})();
