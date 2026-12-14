window.SmartCampusHelpers = {
    toggleFullscreen: function (elementId) {
        const el = elementId ? document.getElementById(elementId) : document.documentElement;
        if (!el) return;
        if (!document.fullscreenElement) {
            el.requestFullscreen?.().catch(() => {});
        } else {
            document.exitFullscreen?.().catch(() => {});
        }
    },
    copyToClipboard: async function (text) {
        try {
            await navigator.clipboard.writeText(text);
            return true;
        } catch {
            return false;
        }
    },
    triggerDownload: function (url) {
        window.open(url, '_blank');
    }
};

