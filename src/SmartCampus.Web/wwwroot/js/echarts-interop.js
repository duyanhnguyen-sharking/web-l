// Apache ECharts JS Interop module — Graphite NOC Palette (self-healing, XSS-safe, offline-ready)

window.SmartCampusCharts = (function () {
    const charts = {};
    const MONO_FONT = "'Cascadia Mono', 'Consolas', 'Courier New', monospace";

    function prefersReducedMotion() {
        return typeof window.matchMedia === 'function'
            && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    }

    function escapeHtml(value) {
        if (value == null) return '';
        return String(value)
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;')
            .replace(/'/g, '&#39;');
    }

    function sanitizeColor(color, fallback) {
        if (typeof color === 'string' && /^(#[0-9a-fA-F]{3,8}|rgba?\([0-9.,\s%]+\))$/.test(color.trim())) {
            return color.trim();
        }
        return fallback;
    }

    function formatAxisTooltip(params, unit) {
        const list = Array.isArray(params) ? params : (params ? [params] : []);
        if (list.length === 0) return '';

        const header = escapeHtml(list[0].axisValueLabel ?? list[0].name ?? '');
        const safeUnit = unit ? ' ' + escapeHtml(unit) : '';
        const rows = list.map(p => {
            const dotColor = sanitizeColor(typeof p.color === 'string' ? p.color : null, '#2EA8E6');
            const name = escapeHtml(p.seriesName ?? '');
            const valText = (p.value === null || p.value === undefined || Number.isNaN(p.value))
                ? '—'
                : `${escapeHtml(p.value)}${safeUnit}`;
            return `<div style="display:flex;align-items:center;justify-content:space-between;gap:12px;margin-top:2px;">`
                + `<span style="display:inline-flex;align-items:center;gap:6px;">`
                + `<span style="width:8px;height:8px;border-radius:50%;background:${dotColor};display:inline-block;"></span>`
                + `${name}</span>`
                + `<strong style="font-variant-numeric:tabular-nums;">${valText}</strong>`
                + `</div>`;
        }).join('');

        return `<div style="min-width:120px;"><div style="margin-bottom:4px;opacity:0.8;">${header}</div>${rows}</div>`;
    }

    function cleanupDetached() {
        for (const id of Object.keys(charts)) {
            const entry = charts[id];
            if (!entry || !entry.el || !entry.el.isConnected) {
                dispose(id);
            }
        }
    }

    function applyOptionToEntry(entry, option) {
        entry.lastOption = option;
        const el = entry.el;
        if (!el || !el.isConnected) {
            dispose(entry.id);
            return;
        }
        if (el.clientWidth === 0 || el.clientHeight === 0) {
            // Defer rendering until ResizeObserver reports non-zero dimensions
            return;
        }
        if (!entry.instance || entry.instance.isDisposed()) {
            entry.instance = echarts.init(el);
        }
        entry.instance.setOption(option, true);
    }

    function ensureEntry(elementId) {
        cleanupDetached();
        const el = document.getElementById(elementId);
        if (!el || !el.isConnected || typeof echarts === 'undefined') return null;

        if (charts[elementId] && charts[elementId].el === el) {
            return charts[elementId];
        }

        dispose(elementId);
        const entry = {
            id: elementId,
            el,
            instance: (el.clientWidth > 0 && el.clientHeight > 0) ? echarts.init(el) : null,
            ro: null,
            lastOption: null
        };

        if (typeof ResizeObserver !== 'undefined') {
            entry.ro = new ResizeObserver(() => {
                if (!entry.el || !entry.el.isConnected) {
                    dispose(elementId);
                    return;
                }
                if (entry.el.clientWidth === 0 || entry.el.clientHeight === 0) return;

                if (!entry.instance || entry.instance.isDisposed()) {
                    entry.instance = echarts.init(entry.el);
                    if (entry.lastOption) {
                        entry.instance.setOption(entry.lastOption, true);
                    }
                } else {
                    entry.instance.resize();
                }
            });
            entry.ro.observe(el);
        }

        charts[elementId] = entry;
        return entry;
    }

    function getThemeColors(isDark) {
        return {
            text: isDark ? '#9AA3B2' : '#525B6B',
            muted: isDark ? '#8B95A7' : '#596375',
            grid: isDark ? 'rgba(237,240,245,0.07)' : 'rgba(20,23,29,0.08)',
            tooltipBg: isDark ? '#181C22' : '#FFFFFF',
            tooltipBorder: isDark ? 'rgba(237,240,245,0.14)' : 'rgba(20,23,29,0.14)',
            tooltipText: isDark ? '#EDF0F5' : '#14171D',
            accent: isDark ? '#2EA8E6' : '#0369A1',
            peak: isDark ? '#D99429' : '#B45309'
        };
    }

    function buildEmptyOption(c, message) {
        return {
            backgroundColor: 'transparent',
            animation: false,
            xAxis: { show: false },
            yAxis: { show: false },
            series: [],
            graphic: {
                type: 'text',
                left: 'center',
                top: 'middle',
                style: {
                    text: message || 'Chưa có dữ liệu biểu đồ',
                    fill: c.muted,
                    fontSize: 13,
                    fontFamily: "'Segoe UI Variable', 'Segoe UI', system-ui, sans-serif"
                }
            }
        };
    }

    function renderLatencyChart(elementId, labels, avgValues, maxValues, isDark) {
        const entry = ensureEntry(elementId);
        if (!entry) return;

        const c = getThemeColors(isDark);
        const safeLabels = Array.isArray(labels) ? labels : [];
        const safeAvg = Array.isArray(avgValues) ? avgValues : [];
        const safeMax = Array.isArray(maxValues) ? maxValues : [];

        if (safeLabels.length === 0) {
            applyOptionToEntry(entry, buildEmptyOption(c, 'Chưa có dữ liệu độ trễ Ping'));
            return;
        }

        const reduced = prefersReducedMotion();
        applyOptionToEntry(entry, {
            backgroundColor: 'transparent',
            animation: !reduced,
            animationDuration: reduced ? 0 : 320,
            tooltip: {
                trigger: 'axis',
                confine: true,
                backgroundColor: c.tooltipBg,
                borderColor: c.tooltipBorder,
                borderWidth: 1,
                textStyle: { color: c.tooltipText, fontSize: 12, fontFamily: MONO_FONT },
                formatter: (params) => formatAxisTooltip(params, 'ms')
            },
            legend: { show: false },
            dataZoom: [{ type: 'inside', filterMode: 'none' }],
            grid: { left: 48, right: 16, top: 20, bottom: 24 },
            xAxis: {
                type: 'category',
                data: safeLabels,
                axisLine: { lineStyle: { color: c.grid } },
                axisTick: { show: false },
                axisLabel: { color: c.muted, fontSize: 11, fontFamily: MONO_FONT }
            },
            yAxis: {
                type: 'value',
                name: 'ms',
                nameTextStyle: { color: c.muted, fontSize: 11, fontFamily: MONO_FONT },
                splitLine: { lineStyle: { color: c.grid } },
                axisLabel: { color: c.muted, fontSize: 11, fontFamily: MONO_FONT }
            },
            series: [
                {
                    name: 'Độ trễ trung bình',
                    type: 'line',
                    smooth: 0.3,
                    connectNulls: false,
                    symbol: 'circle',
                    symbolSize: 4,
                    showSymbol: false,
                    data: safeAvg,
                    itemStyle: { color: c.accent },
                    lineStyle: { width: 2, color: c.accent },
                    areaStyle: {
                        color: new echarts.graphic.LinearGradient(0, 0, 0, 1, [
                            { offset: 0, color: isDark ? 'rgba(46, 168, 230, 0.20)' : 'rgba(3, 105, 161, 0.14)' },
                            { offset: 1, color: 'rgba(46, 168, 230, 0.00)' }
                        ])
                    }
                },
                {
                    name: 'Độ trễ đỉnh',
                    type: 'line',
                    smooth: 0.3,
                    connectNulls: false,
                    symbol: 'none',
                    data: safeMax,
                    itemStyle: { color: c.peak },
                    lineStyle: { width: 1.5, type: 'dashed', color: c.peak }
                }
            ]
        });
    }

    function renderHorizontalBarChart(elementId, labels, values, unit, color, isDark) {
        const entry = ensureEntry(elementId);
        if (!entry) return;

        const c = getThemeColors(isDark);
        const safeLabels = Array.isArray(labels) ? labels : [];
        const safeValues = Array.isArray(values) ? values : [];
        const safeUnit = unit ?? '';
        const safeColor = sanitizeColor(color, c.accent);

        if (safeLabels.length === 0) {
            applyOptionToEntry(entry, buildEmptyOption(c, 'Chưa có dữ liệu'));
            return;
        }

        const reduced = prefersReducedMotion();
        applyOptionToEntry(entry, {
            backgroundColor: 'transparent',
            animation: !reduced,
            animationDuration: reduced ? 0 : 300,
            tooltip: {
                trigger: 'axis',
                confine: true,
                axisPointer: { type: 'shadow' },
                backgroundColor: c.tooltipBg,
                borderColor: c.tooltipBorder,
                borderWidth: 1,
                textStyle: { color: c.tooltipText, fontSize: 12, fontFamily: MONO_FONT },
                formatter: (params) => formatAxisTooltip(params, safeUnit)
            },
            grid: { left: 108, right: 52, top: 8, bottom: 20 },
            xAxis: {
                type: 'value',
                max: safeUnit === '%' ? 100 : null,
                splitLine: { lineStyle: { color: c.grid } },
                axisLabel: { color: c.muted, fontSize: 11, fontFamily: MONO_FONT }
            },
            yAxis: {
                type: 'category',
                inverse: true,
                data: safeLabels,
                axisLine: { show: false },
                axisTick: { show: false },
                axisLabel: { color: c.text, fontSize: 11, fontWeight: 500, fontFamily: MONO_FONT }
            },
            series: [
                {
                    name: 'Giá trị',
                    type: 'bar',
                    barWidth: 12,
                    data: safeValues.map(v => ({
                        value: v,
                        itemStyle: {
                            borderRadius: [0, 4, 4, 0],
                            color: safeUnit === '%' && v >= 90 ? (isDark ? '#E05252' : '#C81E1E')
                                : safeUnit === '%' && v >= 75 ? c.peak
                                    : safeColor
                        }
                    })),
                    label: {
                        show: true,
                        position: 'right',
                        formatter: (p) => `${p.value ?? '—'} ${safeUnit}`,
                        color: c.text,
                        fontSize: 11,
                        fontFamily: MONO_FONT
                    }
                }
            ]
        });
    }

    function renderDeviceMetricsChart(elementId, labels, seriesList, unit, isDark) {
        const entry = ensureEntry(elementId);
        if (!entry) return;

        const c = getThemeColors(isDark);
        const safeLabels = Array.isArray(labels) ? labels : [];
        const safeSeries = Array.isArray(seriesList) ? seriesList : [];
        const safeUnit = unit ?? '';

        if (safeLabels.length === 0 || safeSeries.length === 0) {
            applyOptionToEntry(entry, buildEmptyOption(c, 'Chưa có mẫu dữ liệu đo'));
            return;
        }

        const reduced = prefersReducedMotion();
        applyOptionToEntry(entry, {
            backgroundColor: 'transparent',
            animation: !reduced,
            animationDuration: reduced ? 0 : 300,
            tooltip: {
                trigger: 'axis',
                confine: true,
                backgroundColor: c.tooltipBg,
                borderColor: c.tooltipBorder,
                borderWidth: 1,
                textStyle: { color: c.tooltipText, fontSize: 12, fontFamily: MONO_FONT },
                formatter: (params) => formatAxisTooltip(params, safeUnit)
            },
            legend: {
                top: 0,
                right: 8,
                itemWidth: 14,
                itemHeight: 8,
                textStyle: { color: c.text, fontSize: 12 }
            },
            grid: { left: 48, right: 16, top: 32, bottom: 24 },
            xAxis: {
                type: 'category',
                data: safeLabels,
                axisLine: { lineStyle: { color: c.grid } },
                axisTick: { show: false },
                axisLabel: { color: c.muted, fontSize: 11, fontFamily: MONO_FONT }
            },
            yAxis: {
                type: 'value',
                name: safeUnit,
                max: safeUnit === '%' ? 100 : null,
                nameTextStyle: { color: c.muted, fontSize: 11, fontFamily: MONO_FONT },
                splitLine: { lineStyle: { color: c.grid } },
                axisLabel: { color: c.muted, fontSize: 11, fontFamily: MONO_FONT }
            },
            series: safeSeries.map(s => {
                const lineColor = sanitizeColor(s && s.color, c.accent);
                const vals = s && Array.isArray(s.values) ? s.values : [];
                return {
                    name: s && s.name ? String(s.name) : '',
                    type: 'line',
                    smooth: 0.3,
                    connectNulls: false,
                    symbol: 'circle',
                    symbolSize: 4,
                    showSymbol: vals.length <= 1,
                    data: vals,
                    itemStyle: { color: lineColor },
                    lineStyle: { width: 2, color: lineColor },
                    areaStyle: s && s.area ? { opacity: 0.12, color: lineColor } : undefined
                };
            })
        });
    }

    function renderGroupedBarChart(elementId, labels, seriesList, unit, isDark) {
        const entry = ensureEntry(elementId);
        if (!entry) return;

        const c = getThemeColors(isDark);
        const safeLabels = Array.isArray(labels) ? labels : [];
        const safeSeries = Array.isArray(seriesList) ? seriesList : [];
        const safeUnit = unit ?? '';

        if (safeLabels.length === 0 || safeSeries.length === 0) {
            applyOptionToEntry(entry, buildEmptyOption(c, 'Chưa có dữ liệu biểu đồ'));
            return;
        }

        const reduced = prefersReducedMotion();
        applyOptionToEntry(entry, {
            backgroundColor: 'transparent',
            animation: !reduced,
            animationDuration: reduced ? 0 : 320,
            tooltip: {
                trigger: 'axis',
                confine: true,
                axisPointer: { type: 'shadow' },
                backgroundColor: c.tooltipBg,
                borderColor: c.tooltipBorder,
                borderWidth: 1,
                textStyle: { color: c.tooltipText, fontSize: 12, fontFamily: MONO_FONT },
                formatter: (params) => formatAxisTooltip(params, safeUnit)
            },
            legend: {
                top: 0,
                right: 8,
                itemWidth: 14,
                itemHeight: 8,
                textStyle: { color: c.text, fontSize: 12 }
            },
            grid: { left: 48, right: 16, top: 34, bottom: 44 },
            xAxis: {
                type: 'category',
                data: safeLabels,
                axisLine: { lineStyle: { color: c.grid } },
                axisTick: { show: false },
                axisLabel: {
                    color: c.muted,
                    fontSize: 11,
                    interval: 0,
                    rotate: safeLabels.length > 6 ? 24 : 0,
                    fontFamily: MONO_FONT
                }
            },
            yAxis: {
                type: 'value',
                name: safeUnit,
                max: safeUnit === '%' ? 100 : null,
                nameTextStyle: { color: c.muted, fontSize: 11, fontFamily: MONO_FONT },
                splitLine: { lineStyle: { color: c.grid } },
                axisLabel: { color: c.muted, fontSize: 11, fontFamily: MONO_FONT }
            },
            series: safeSeries.map(s => {
                const barColor = sanitizeColor(s && s.color, c.accent);
                const vals = s && Array.isArray(s.values) ? s.values : [];
                return {
                    name: s && s.name ? String(s.name) : '',
                    type: s && s.type === 'line' ? 'line' : 'bar',
                    barMaxWidth: 26,
                    smooth: 0.25,
                    data: vals,
                    itemStyle: {
                        color: barColor,
                        borderRadius: s && s.type === 'line' ? 0 : [4, 4, 0, 0]
                    },
                    lineStyle: s && s.type === 'line' ? { width: 2, color: barColor } : undefined
                };
            })
        });
    }

    function renderWifiHeatmap(elementId, points, isDark) {
        const entry = ensureEntry(elementId);
        if (!entry) return;

        const c = getThemeColors(isDark);
        const list = Array.isArray(points) ? points : [];
        if (list.length === 0) {
            applyOptionToEntry(entry, buildEmptyOption(c, 'Chưa có Access Point nào được giám sát'));
            return;
        }

        const floors = Array.from(new Set(list.map(p => String(p.buildingOrFloor ?? 'Tầng 1'))));
        const rooms = Array.from(new Set(list.map(p => String(p.assetCode ?? p.roomName ?? 'AP'))));
        const cellMeta = {};
        const data = list.map(p => {
            const xIdx = rooms.indexOf(String(p.assetCode ?? p.roomName ?? 'AP'));
            const yIdx = floors.indexOf(String(p.buildingOrFloor ?? 'Tầng 1'));
            const score = typeof p.qualityScore === 'number' ? p.qualityScore : 0;
            cellMeta[`${xIdx}_${yIdx}`] = p;
            return [xIdx, yIdx, score];
        });

        const reduced = prefersReducedMotion();
        applyOptionToEntry(entry, {
            backgroundColor: 'transparent',
            animation: !reduced,
            animationDuration: reduced ? 0 : 320,
            tooltip: {
                position: 'top',
                confine: true,
                backgroundColor: c.tooltipBg,
                borderColor: c.tooltipBorder,
                borderWidth: 1,
                textStyle: { color: c.tooltipText, fontSize: 12, fontFamily: MONO_FONT },
                formatter: (params) => {
                    const val = params && Array.isArray(params.value) ? params.value : [0, 0, 0];
                    const p = cellMeta[`${val[0]}_${val[1]}`];
                    if (!p) return '';
                    return `<div style="min-width:190px;">`
                        + `<div style="font-weight:600;margin-bottom:4px;">${escapeHtml(p.assetCode)} — ${escapeHtml(p.name)}</div>`
                        + `<div style="opacity:0.8;margin-bottom:6px;">${escapeHtml(p.buildingOrFloor)} · ${escapeHtml(p.roomName)}</div>`
                        + `<div>Điểm chất lượng: <strong>${escapeHtml(p.qualityScore)}/100 (${escapeHtml(p.qualityGrade)})</strong></div>`
                        + `<div>Thiết bị kết nối: <strong>${escapeHtml(p.connectedClients)} clients</strong></div>`
                        + `<div>Tín hiệu trung bình: <strong>${escapeHtml(p.signalDbm)} dBm</strong></div>`
                        + `<div>Nghẽn kênh sóng: <strong>${escapeHtml(p.channelUtilPercent)}%</strong></div>`
                        + `<div>Độ trễ Ping: <strong>${p.pingMs != null ? escapeHtml(p.pingMs) + ' ms' : '—'}</strong></div>`
                        + `</div>`;
                }
            },
            grid: { left: 96, right: 24, top: 18, bottom: 58 },
            xAxis: {
                type: 'category',
                data: rooms,
                splitArea: { show: true, areaStyle: { color: isDark ? ['rgba(255,255,255,0.02)', 'rgba(255,255,255,0.04)'] : ['rgba(15,23,42,0.02)', 'rgba(15,23,42,0.04)'] } },
                axisLabel: { color: c.text, fontSize: 11, fontFamily: MONO_FONT }
            },
            yAxis: {
                type: 'category',
                data: floors,
                splitArea: { show: true },
                axisLabel: { color: c.text, fontSize: 11, fontFamily: MONO_FONT }
            },
            visualMap: {
                min: 0,
                max: 100,
                calculable: false,
                orient: 'horizontal',
                left: 'center',
                bottom: 4,
                itemWidth: 12,
                itemHeight: 160,
                text: ['Tốt (100)', 'Kém (0)'],
                textStyle: { color: c.muted, fontSize: 11 },
                inRange: {
                    color: isDark
                        ? ['#B91C1C', '#D97706', '#059669', '#10B981']
                        : ['#DC2626', '#F59E0B', '#10B981', '#059669']
                }
            },
            series: [{
                name: 'Chất lượng Wi-Fi',
                type: 'heatmap',
                data: data,
                label: {
                    show: true,
                    color: '#FFFFFF',
                    fontSize: 12,
                    fontWeight: 600,
                    fontFamily: MONO_FONT,
                    formatter: (p) => {
                        const meta = cellMeta[`${p.value[0]}_${p.value[1]}`];
                        const clients = meta ? meta.connectedClients : 0;
                        return `${p.value[2]}đ\n${clients} máy`;
                    }
                },
                itemStyle: {
                    borderRadius: 6,
                    borderWidth: 2,
                    borderColor: isDark ? '#14171D' : '#F8FAFC'
                }
            }]
        });
    }

    function dispose(elementId) {
        const entry = charts[elementId];
        if (entry) {
            if (entry.ro) entry.ro.disconnect();
            if (entry.instance && !entry.instance.isDisposed()) entry.instance.dispose();
            delete charts[elementId];
        }
    }

    return { renderLatencyChart, renderHorizontalBarChart, renderDeviceMetricsChart, renderGroupedBarChart, renderWifiHeatmap, dispose };
})();
