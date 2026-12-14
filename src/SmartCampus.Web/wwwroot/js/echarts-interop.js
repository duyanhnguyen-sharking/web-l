// Apache ECharts JS Interop module for Smart Campus NOC Dashboard & Device Performance

window.SmartCampusCharts = (function () {
    const charts = {};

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

    function renderLatencyChart(elementId, labels, avgValues, maxValues, isDark) {
        const chart = ensureChart(elementId);
        if (!chart) return;

        const textColor = isDark ? '#94A3B8' : '#475569';
        const gridColor = isDark ? 'rgba(148,163,184,0.12)' : 'rgba(15,23,42,0.08)';

        chart.setOption({
            backgroundColor: 'transparent',
            tooltip: {
                trigger: 'axis',
                backgroundColor: isDark ? '#0F172A' : '#FFFFFF',
                borderColor: isDark ? '#334155' : '#CBD5E1',
                textStyle: { color: isDark ? '#F8FAFC' : '#0F172A', fontSize: 12 }
            },
            legend: {
                top: 0,
                right: 8,
                textStyle: { color: textColor, fontSize: 12 }
            },
            grid: { left: 44, right: 16, top: 34, bottom: 26 },
            xAxis: {
                type: 'category',
                data: labels,
                axisLine: { lineStyle: { color: gridColor } },
                axisLabel: { color: textColor, fontSize: 11 }
            },
            yAxis: {
                type: 'value',
                name: 'ms',
                nameTextStyle: { color: textColor, fontSize: 11 },
                splitLine: { lineStyle: { color: gridColor } },
                axisLabel: { color: textColor, fontSize: 11 }
            },
            series: [
                {
                    name: 'Độ trễ TB (ms)',
                    type: 'line',
                    smooth: true,
                    symbol: 'circle',
                    symbolSize: 5,
                    data: avgValues,
                    itemStyle: { color: '#38BDF8' },
                    lineStyle: { width: 2.5, color: '#38BDF8' },
                    areaStyle: {
                        color: new echarts.graphic.LinearGradient(0, 0, 0, 1, [
                            { offset: 0, color: 'rgba(56, 189, 248, 0.35)' },
                            { offset: 1, color: 'rgba(56, 189, 248, 0.02)' }
                        ])
                    }
                },
                {
                    name: 'Độ trễ Đỉnh (ms)',
                    type: 'line',
                    smooth: true,
                    symbol: 'none',
                    data: maxValues,
                    itemStyle: { color: '#F59E0B' },
                    lineStyle: { width: 1.8, type: 'dashed', color: '#F59E0B' }
                }
            ]
        }, true);
    }

    function renderHorizontalBarChart(elementId, labels, values, unit, color, isDark) {
        const chart = ensureChart(elementId);
        if (!chart) return;

        const textColor = isDark ? '#CBD5E1' : '#334155';
        const gridColor = isDark ? 'rgba(148,163,184,0.10)' : 'rgba(15,23,42,0.08)';

        chart.setOption({
            backgroundColor: 'transparent',
            tooltip: {
                trigger: 'axis',
                axisPointer: { type: 'shadow' },
                backgroundColor: isDark ? '#0F172A' : '#FFFFFF',
                borderColor: isDark ? '#334155' : '#CBD5E1',
                textStyle: { color: isDark ? '#F8FAFC' : '#0F172A', fontSize: 12 },
                valueFormatter: (val) => `${val} ${unit}`
            },
            grid: { left: 105, right: 48, top: 8, bottom: 18 },
            xAxis: {
                type: 'value',
                max: unit === '%' ? 100 : null,
                splitLine: { lineStyle: { color: gridColor } },
                axisLabel: { color: textColor, fontSize: 10 }
            },
            yAxis: {
                type: 'category',
                inverse: true,
                data: labels,
                axisLine: { show: false },
                axisTick: { show: false },
                axisLabel: { color: textColor, fontSize: 11, fontWeight: 600 }
            },
            series: [
                {
                    type: 'bar',
                    barWidth: 14,
                    data: values.map(v => ({
                        value: v,
                        itemStyle: {
                            borderRadius: [0, 6, 6, 0],
                            color: unit === '%' && v >= 90 ? '#EF4444'
                                : unit === '%' && v >= 75 ? '#F59E0B'
                                    : color
                        }
                    })),
                    label: {
                        show: true,
                        position: 'right',
                        formatter: `{c} ${unit}`,
                        color: textColor,
                        fontSize: 11
                    }
                }
            ]
        }, true);
    }

    function renderDeviceMetricsChart(elementId, labels, seriesList, unit, isDark) {
        const chart = ensureChart(elementId);
        if (!chart) return;

        const textColor = isDark ? '#94A3B8' : '#475569';
        const gridColor = isDark ? 'rgba(148,163,184,0.12)' : 'rgba(15,23,42,0.08)';

        chart.setOption({
            backgroundColor: 'transparent',
            tooltip: {
                trigger: 'axis',
                backgroundColor: isDark ? '#0F172A' : '#FFFFFF',
                borderColor: isDark ? '#334155' : '#CBD5E1',
                textStyle: { color: isDark ? '#F8FAFC' : '#0F172A', fontSize: 12 }
            },
            legend: { top: 0, right: 8, textStyle: { color: textColor, fontSize: 12 } },
            grid: { left: 48, right: 18, top: 36, bottom: 26 },
            xAxis: {
                type: 'category',
                data: labels,
                axisLabel: { color: textColor, fontSize: 11 }
            },
            yAxis: {
                type: 'value',
                name: unit,
                max: unit === '%' ? 100 : null,
                nameTextStyle: { color: textColor, fontSize: 11 },
                splitLine: { lineStyle: { color: gridColor } },
                axisLabel: { color: textColor, fontSize: 11 }
            },
            series: seriesList.map(s => ({
                name: s.name,
                type: 'line',
                smooth: true,
                symbol: 'none',
                data: s.values,
                itemStyle: { color: s.color },
                lineStyle: { width: 2.2, color: s.color },
                areaStyle: s.area ? { opacity: 0.14, color: s.color } : undefined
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

