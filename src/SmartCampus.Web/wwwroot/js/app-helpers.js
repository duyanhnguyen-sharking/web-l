window.SmartCampusHelpers = (function () {
    function legacyCopy(text) {
        const previousFocus = document.activeElement;
        const field = Object.assign(document.createElement('textarea'), { value: text });
        field.setAttribute('readonly', '');
        field.style.cssText = 'position:fixed;inset-block-start:0;opacity:0;pointer-events:none;';
        document.body.append(field);
        field.select();
        try {
            return document.execCommand('copy');
        } catch {
            return false;
        } finally {
            field.remove();
            previousFocus?.focus?.({ preventScroll: true });
        }
    }

    return {
        setColorScheme: function (isDark) {
            const scheme = isDark ? 'dark' : 'light';
            document.documentElement.dataset.theme = scheme;
            document.documentElement.style.colorScheme = scheme;
        },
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
            if (!text) return false;
            try {
                if (navigator.clipboard && window.isSecureContext) {
                    await navigator.clipboard.writeText(text);
                    return true;
                }
            } catch {
                // Fall through to synchronous fallback for plain HTTP LAN hosts
            }
            return legacyCopy(text);
        },
        triggerDownload: function (url) {
            window.open(url, '_blank');
        },
        focusElementById: function (elementId) {
            document.getElementById(elementId)?.focus({ preventScroll: true });
        }
    };
})();
