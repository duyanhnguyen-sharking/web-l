// Isolated Cytoscape.js module for Smart Campus Network Topology
// Keeps <div id="topology-canvas"> completely outside Blazor DOM diffing.

window.SmartCampusTopology = (function () {
    const instances = {};

    const STATUS_COLORS = {
        Online: { border: '#34B37E', bg: '#16241F', bgLight: '#ECFDF3', badge: '#34B37E' },
        Warning: { border: '#D99429', bg: '#272015', bgLight: '#FFFBEB', badge: '#D99429' },
        Critical: { border: '#E05252', bg: '#2B181A', bgLight: '#FEF2F2', badge: '#E05252' },
        Suppressed: { border: '#E07B39', bg: '#2A1D16', bgLight: '#FFF7ED', badge: '#E07B39' },
        Maintenance: { border: '#4C8BF5', bg: '#182130', bgLight: '#EFF6FF', badge: '#4C8BF5' },
        Unknown: { border: '#70798A', bg: '#1E222A', bgLight: '#F2F4F7', badge: '#70798A' }
    };

    function getDeviceSvgDataUri(deviceType, color) {
        const icons = {
            Firewall: `<path d="M12 3l7 3v5c0 4.9-3 8.8-7 10-4-1.2-7-5.1-7-10V6l7-3z" fill="none" stroke="${color}" stroke-width="2"/><path d="M9 12h6M12 9v6" stroke="${color}" stroke-width="1.8"/>`,
            Router: `<rect x="3" y="11" width="18" height="8" rx="2" fill="none" stroke="${color}" stroke-width="2"/><path d="M7 11V6M17 11V6M7 15h2M11 15h2M15 15h2" stroke="${color}" stroke-width="2" stroke-linecap="round"/>`,
            Switch: `<rect x="2" y="7" width="20" height="10" rx="2" fill="none" stroke="${color}" stroke-width="2"/><path d="M6 12h2M10 12h2M14 12h2M18 12h0.5" stroke="${color}" stroke-width="2.2" stroke-linecap="round"/>`,
            AccessPoint: `<circle cx="12" cy="17" r="2" fill="${color}"/><path d="M8.5 14a5 5 0 0 1 7 0M5.5 11a9 9 0 0 1 13 0" fill="none" stroke="${color}" stroke-width="2" stroke-linecap="round"/>`,
            Server: `<rect x="4" y="3" width="16" height="7" rx="1.5" fill="none" stroke="${color}" stroke-width="2"/><rect x="4" y="14" width="16" height="7" rx="1.5" fill="none" stroke="${color}" stroke-width="2"/><circle cx="8" cy="6.5" r="1" fill="${color}"/><circle cx="8" cy="17.5" r="1" fill="${color}"/>`,
            Workstation: `<rect x="3" y="4" width="18" height="12" rx="2" fill="none" stroke="${color}" stroke-width="2"/><path d="M8 20h8M12 16v4" stroke="${color}" stroke-width="2" stroke-linecap="round"/>`,
            UPS: `<rect x="5" y="3" width="14" height="18" rx="2" fill="none" stroke="${color}" stroke-width="2"/><path d="M13 7l-3 5h4l-3 5" fill="none" stroke="${color}" stroke-width="2" stroke-linejoin="round"/>`,
            Printer: `<path d="M6 9V4h12v5M6 18H4a2 2 0 0 1-2-2v-5a2 2 0 0 1 2-2h16a2 2 0 0 1 2 2v5a2 2 0 0 1-2 2h-2" fill="none" stroke="${color}" stroke-width="2"/><rect x="6" y="14" width="12" height="6" fill="none" stroke="${color}" stroke-width="2"/>`
        };
        const path = icons[deviceType] || icons.Switch;
        const svg = `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" width="44" height="44">${path}</svg>`;
        return 'data:image/svg+xml;base64,' + window.btoa(svg);
    }

    function buildElements(graphData, isDark) {
        const elements = [];
        for (const n of graphData.nodes) {
            const palette = STATUS_COLORS[n.status] || STATUS_COLORS.Unknown;
            const iconColor = isDark ? '#F8FAFC' : palette.border;
            const subLine = n.status === 'Critical'
                ? 'Mất kết nối (Nguyên nhân gốc)'
                : n.status === 'Suppressed'
                    ? 'Bị cô lập (BFS)'
                    : n.latestPingMs != null
                        ? `${n.ipAddress} · ${n.latestPingMs} ms`
                        : n.ipAddress;

            elements.push({
                group: 'nodes',
                data: {
                    id: 'd_' + n.id,
                    deviceId: n.id,
                    label: `${n.assetCode}\n${n.name}\n${subLine}`,
                    status: n.status,
                    deviceType: n.deviceType,
                    isRoot: n.isRootGateway,
                    borderColor: palette.border,
                    bgColor: isDark ? palette.bg : palette.bgLight,
                    iconUrl: getDeviceSvgDataUri(n.deviceType, iconColor)
                },
                position: { x: n.posX || 200, y: n.posY || 200 },
                classes: n.status.toLowerCase() + (n.isRootGateway ? ' root-node' : '')
            });
        }

        for (const e of graphData.edges) {
            elements.push({
                group: 'edges',
                data: {
                    id: 'l_' + e.id,
                    linkId: e.id,
                    source: 'd_' + e.source,
                    target: 'd_' + e.target,
                    label: e.label || '',
                    linkType: e.linkType,
                    status: e.status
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
                    'font-family': 'Segoe UI, Inter, sans-serif',
                    'font-size': 11,
                    'font-weight': 600,
                    'color': textColor,
                    'text-background-color': textBg,
                    'text-background-opacity': 1,
                    'text-background-padding': '4px',
                    'text-background-shape': 'roundrectangle',
                    'transition-property': 'border-width, border-color, background-color',
                    'transition-duration': '0.25s'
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
                    'line-color': isDark ? '#9AA3B2' : '#6C7689'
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

    function init(containerId, graphData, dotNetRef, isDark, canEdit) {
        dispose(containerId);
        const container = document.getElementById(containerId);
        if (!container || typeof cytoscape === 'undefined') return false;
        if (container.clientWidth === 0 || container.clientHeight === 0) return false;

        const cy = cytoscape({
            container: container,
            elements: buildElements(graphData, isDark),
            style: buildStyle(isDark),
            layout: { name: 'preset' },
            minZoom: 0.35,
            maxZoom: 2.5,
            wheelSensitivity: 0.2,
            autoungrabify: !canEdit
        });

        cy.on('tap', 'node', function (evt) {
            const devId = evt.target.data('deviceId');
            if (dotNetRef && devId) {
                dotNetRef.invokeMethodAsync('OnNodeSelected', devId);
            }
        });

        cy.on('tap', 'edge', function (evt) {
            const linkId = evt.target.data('linkId');
            if (dotNetRef && linkId) {
                dotNetRef.invokeMethodAsync('OnEdgeSelected', linkId);
            }
        });

        cy.on('dragfree', 'node', function (evt) {
            if (!canEdit || !dotNetRef) return;
            const node = evt.target;
            const pos = node.position();
            dotNetRef.invokeMethodAsync('OnNodePositionChanged', node.data('deviceId'), pos.x, pos.y);
        });

        // Efficient background processing: pause Critical-node pulse when tab is hidden,
        // container is skipped/off-screen, or user prefers reduced motion.
        let pulseState = false;
        let pulseTimer = null;
        let isSkipped = false;
        const reducedMotionQuery = window.matchMedia ? window.matchMedia('(prefers-reduced-motion: reduce)') : null;

        function shouldRunPulse() {
            if (cy.destroyed()) return false;
            if (document.hidden || isSkipped) return false;
            if (reducedMotionQuery && reducedMotionQuery.matches) return false;
            return true;
        }

        function syncPulseLoop() {
            if (shouldRunPulse()) {
                if (!pulseTimer) {
                    pulseTimer = setInterval(() => {
                        if (!shouldRunPulse()) {
                            syncPulseLoop();
                            return;
                        }
                        pulseState = !pulseState;
                        const critNodes = cy.nodes('.critical');
                        if (pulseState) critNodes.addClass('pulse-on');
                        else critNodes.removeClass('pulse-on');
                    }, 700);
                }
            } else if (pulseTimer) {
                clearInterval(pulseTimer);
                pulseTimer = null;
                if (!cy.destroyed()) cy.nodes('.critical').removeClass('pulse-on');
            }
        }

        const onVisibilityChange = () => syncPulseLoop();
        document.addEventListener('visibilitychange', onVisibilityChange);

        const onReducedMotionChange = () => syncPulseLoop();
        if (reducedMotionQuery && reducedMotionQuery.addEventListener) {
            reducedMotionQuery.addEventListener('change', onReducedMotionChange);
        }

        let onContentVisibilityChange = null;
        let io = null;
        if ('contentVisibility' in document.documentElement.style) {
            onContentVisibilityChange = (event) => {
                isSkipped = Boolean(event.skipped);
                syncPulseLoop();
            };
            container.addEventListener('contentvisibilityautostatechange', onContentVisibilityChange);
        } else if (typeof IntersectionObserver !== 'undefined') {
            io = new IntersectionObserver((entries) => {
                for (const entry of entries) {
                    isSkipped = !entry.isIntersecting;
                    syncPulseLoop();
                }
            }, { rootMargin: '120px' });
            io.observe(container);
        }

        syncPulseLoop();

        // Auto-resize Cytoscape whenever container changes width/height (inspector panel, sidebar, tabs)
        let resizeRaf = 0;
        const ro = typeof ResizeObserver !== 'undefined'
            ? new ResizeObserver(() => {
                if (resizeRaf) cancelAnimationFrame(resizeRaf);
                resizeRaf = requestAnimationFrame(() => {
                    if (!cy.destroyed()) {
                        cy.resize();
                    }
                });
            })
            : null;
        if (ro) ro.observe(container);

        cy.fit(undefined, 40);
        requestAnimationFrame(() => {
            if (!cy.destroyed()) {
                cy.resize();
                cy.fit(undefined, 40);
            }
        });
        instances[containerId] = {
            cy,
            ro,
            io,
            container,
            onVisibilityChange,
            onContentVisibilityChange,
            reducedMotionQuery,
            onReducedMotionChange,
            stopPulse: () => {
                if (pulseTimer) {
                    clearInterval(pulseTimer);
                    pulseTimer = null;
                }
            },
            isDark,
            canEdit
        };
        return true;
    }

    function updateDelta(containerId, graphData, isDark) {
        const inst = instances[containerId];
        if (!inst || !inst.cy || inst.cy.destroyed()) return;
        const cy = inst.cy;

        const themeChanged = inst.isDark !== isDark;
        if (themeChanged) {
            inst.isDark = isDark;
            cy.style(buildStyle(isDark));
        }

        const expectedNodeIds = new Set();
        const expectedEdgeIds = new Set();

        cy.batch(() => {
            for (const n of graphData.nodes) {
                const id = 'd_' + n.id;
                expectedNodeIds.add(id);
                const palette = STATUS_COLORS[n.status] || STATUS_COLORS.Unknown;
                const iconColor = isDark ? '#F8FAFC' : palette.border;
                const subLine = n.status === 'Critical'
                    ? 'Mất kết nối (Nguyên nhân gốc)'
                    : n.status === 'Suppressed'
                        ? 'Bị cô lập (BFS)'
                        : n.latestPingMs != null
                            ? `${n.ipAddress} · ${n.latestPingMs} ms`
                            : n.ipAddress;

                const existing = cy.getElementById(id);
                if (existing.length > 0) {
                    existing.data({
                        label: `${n.assetCode}\n${n.name}\n${subLine}`,
                        status: n.status,
                        borderColor: palette.border,
                        bgColor: isDark ? palette.bg : palette.bgLight,
                        iconUrl: getDeviceSvgDataUri(n.deviceType, iconColor)
                    });
                    existing.classes(n.status.toLowerCase() + (n.isRootGateway ? ' root-node' : ''));
                } else {
                    cy.add({
                        group: 'nodes',
                        data: {
                            id, deviceId: n.id,
                            label: `${n.assetCode}\n${n.name}\n${subLine}`,
                            status: n.status, deviceType: n.deviceType, isRoot: n.isRootGateway,
                            borderColor: palette.border,
                            bgColor: isDark ? palette.bg : palette.bgLight,
                            iconUrl: getDeviceSvgDataUri(n.deviceType, iconColor)
                        },
                        position: { x: n.posX || 200, y: n.posY || 200 },
                        classes: n.status.toLowerCase() + (n.isRootGateway ? ' root-node' : '')
                    });
                }
            }

            for (const e of graphData.edges) {
                const id = 'l_' + e.id;
                expectedEdgeIds.add(id);
                const existing = cy.getElementById(id);
                const cls = (e.status || 'Up').toLowerCase() + ' link-' + (e.linkType || 'Ethernet').toLowerCase();
                if (existing.length > 0) {
                    existing.data({ label: e.label || '', status: e.status });
                    existing.classes(cls);
                } else if (cy.getElementById('d_' + e.source).length > 0 && cy.getElementById('d_' + e.target).length > 0) {
                    cy.add({
                        group: 'edges',
                        data: { id, linkId: e.id, source: 'd_' + e.source, target: 'd_' + e.target, label: e.label || '', status: e.status },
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
        const roots = inst.cy.nodes('.root-node');
        inst.cy.layout({
            name: 'breadthfirst',
            directed: true,
            roots: roots.length > 0 ? roots : undefined,
            padding: 40,
            spacingFactor: 1.45,
            animate: true,
            animationDuration: 350
        }).run();
    }

    function dispose(containerId) {
        const inst = instances[containerId];
        if (inst) {
            if (inst.stopPulse) inst.stopPulse();
            if (inst.onVisibilityChange) document.removeEventListener('visibilitychange', inst.onVisibilityChange);
            if (inst.container && inst.onContentVisibilityChange) {
                inst.container.removeEventListener('contentvisibilityautostatechange', inst.onContentVisibilityChange);
            }
            if (inst.reducedMotionQuery && inst.onReducedMotionChange && inst.reducedMotionQuery.removeEventListener) {
                inst.reducedMotionQuery.removeEventListener('change', inst.onReducedMotionChange);
            }
            if (inst.io) inst.io.disconnect();
            if (inst.ro) inst.ro.disconnect();
            if (inst.cy && !inst.cy.destroyed()) inst.cy.destroy();
            delete instances[containerId];
        }
    }

    return { init, updateDelta, fit, zoom, autoLayout, dispose };
})();

