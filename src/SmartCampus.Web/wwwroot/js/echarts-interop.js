// Apache ECharts JS Interop module — Graphite NOC Palette

window.SmartCampusCharts = (function () {
    const charts = {};
    const MONO_FONT = "'Cascadia Mono', 'JetBrains Mono', 'Consolas', monospace";

    function ensureChart(elementId) {
        const el = document.getElementById(elementId);
        if (!el || typeof echarts === 'undefined') return null;

        if (charts[elementId] && charts[elementId].el === el) {
            return charts[elementId].instance;
        }

        dispose(elementId);
        const instance = echarts.init(el);
        const ro = new ResizeObserver(() => {
            if (!instance.isDisposed()) instance.resize();
        });
        ro.observe(el);
        charts[elementId] = { instance, el, ro };
        return instance;
    }

    function getThemeColors(isDark) {
        return {
            text: isDark ? '#9AA3B2' : '#525B6B',
            muted: isDark ? '#70798A' : '#6C7689',
            grid: isDark ? 'rgba(237,240,245,0.07)' : 'rgba(20,23,29,0.08)',
            tooltipBg: isDark ? '#181C22' : '#FFFFFF',
            tooltipBorder: isDark ? 'rgba(237,240,245,0.14)' : 'rgba(20,23,29,0.14)',
            tooltipText: isDark ? '#EDF0F5' : '#14171D',
            accent: isDark ? '#2EA8E6' : '#0369A1',
            peak: isDark ? '#D99429' : '#B45309'
        };
    }

    function renderLatencyChart(elementId, labels, avgValues, maxValues, isDark) {
        const chart = ensureChart(elementId);
        if (!chart) return;

        const c = getThemeColors(isDark);

        chart.setOption({
            backgroundColor: 'transparent',
            animationDuration: 320,
            tooltip: {
                trigger: 'axis',
                backgroundColor: c.tooltipBg,
                borderColor: c.tooltipBorder,
                borderWidth: 1,
                textStyle: { color: c.tooltipText, fontSize: 12, fontFamily: MONO_FONT }
            },
            // Header in Home.razor displays the clean legend — avoid duplicate legend
            legend: { show: false },
            grid: { left: 44, right: 16, top: 20, bottom: 24 },
            xAxis: {
                type: 'category',
                data: labels,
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
                    symbol: 'circle',
                    symbolSize: 4,
                    showSymbol: false,
                    data: avgValues,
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
                    symbol: 'none',
                    data: maxValues,
                    itemStyle: { color: c.peak },
                    lineStyle: { width: 1.5, type: 'dashed', color: c.peak }
                }
            ]
        }, true);
    }

    function renderHorizontalBarChart(elementId, labels, values, unit, color, isDark) {
        const chart = ensureChart(elementId);
        if (!chart) return;

        const c = getThemeColors(isDark);

        chart.setOption({
            backgroundColor: 'transparent',
            animationDuration: 300,
            tooltip: {
                trigger: 'axis',
                axisPointer: { type: 'shadow' },
                backgroundColor: c.tooltipBg,
                borderColor: c.tooltipBorder,
                borderWidth: 1,
                textStyle: { color: c.tooltipText, fontSize: 12, fontFamily: MONO_FONT },
                valueFormatter: (val) => `${val} ${unit}`
            },
            grid: { left: 108, right: 52, top: 8, bottom: 20 },
            xAxis: {
                type: 'value',
                max: unit === '%' ? 100 : null,
                splitLine: { lineStyle: { color: c.grid } },
                axisLabel: { color: c.muted, fontSize: 11, fontFamily: MONO_FONT }
            },
            yAxis: {
                type: 'category',
                inverse: true,
                data: labels,
                axisLine: { show: false },
                axisTick: { show: false },
                axisLabel: { color: c.text, fontSize: 11, fontWeight: 500, fontFamily: MONO_FONT }
            },
            series: [
                {
                    type: 'bar',
                    barWidth: 12,
                    data: values.map(v => ({
                        value: v,
                        itemStyle: {
                            borderRadius: [0, 4, 4, 0],
                            color: unit === '%' && v >= 90 ? (isDark ? '#E05252' : '#C81E1E')
                                : unit === '%' && v >= 75 ? c.peak
                                    : color
                        }
                    })),
                    label: {
                        show: true,
                        position: 'right',
                        formatter: `{c} ${unit}`,
                        color: c.text,
                        fontSize: 11,
                        fontFamily: MONO_FONT
                    }
                }
            ]
        }, true);
    }

    function renderDeviceMetricsChart(elementId, labels, seriesList, unit, isDark) {
        const chart = ensureChart(elementId);
        if (!chart) return;

        const c = getThemeColors(isDark);

        chart.setOption({
            backgroundColor: 'transparent',
            animationDuration: 300,
            tooltip: {
                trigger: 'axis',
                backgroundColor: c.tooltipBg,
                borderColor: c.tooltipBorder,
                borderWidth: 1,
                textStyle: { color: c.tooltipText, fontSize: 12, fontFamily: MONO_FONT }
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
                data: labels,
                axisLine: { lineStyle: { color: c.grid } },
                axisTick: { show: false },
                axisLabel: { color: c.muted, fontSize: 11, fontFamily: MONO_FONT }
            },
            yAxis: {
                type: 'value',
                name: unit,
                max: unit === '%' ? 100 : null,
                nameTextStyle: { color: c.muted, fontSize: 11, fontFamily: MONO_FONT },
                splitLine: { lineStyle: { color: c.grid } },
                axisLabel: { color: c.muted, fontSize: 11, fontFamily: MONO_FONT }
            },
            series: seriesList.map(s => ({
                name: s.name,
                type: 'line',
                smooth: 0.3,
                symbol: 'none',
                data: s.values,
                itemStyle: { color: s.color },
                lineStyle: { width: 2, color: s.color },
                areaStyle: s.area ? { opacity: 0.12, color: s.color } : undefined
            }))
        }, true);
    }

    function dispose(elementId) {
        const entry = charts[elementId];
        if (entry) {
            entry.ro.disconnect();
            if (!entry.instance.isDisposed()) entry.instance.dispose();
            delete charts[elementId];
        }
    }

    return { renderLatencyChart, renderHorizontalBarChart, renderDeviceMetricsChart, dispose };
})();
