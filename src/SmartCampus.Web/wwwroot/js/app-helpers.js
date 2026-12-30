window.SmartCampusHelpers = {
    setThemeClass: function (isDark) {
        const root = document.documentElement;
        if (!root) return;
        const dark = !!isDark;
        const scheme = dark ? 'dark' : 'light';
        root.classList.toggle('noc-theme-dark', dark);
        root.classList.toggle('noc-theme-light', !dark);
        root.dataset.theme = scheme;
        root.style.colorScheme = scheme;
    },
    setColorScheme: function (isDark) {
        this.setThemeClass(isDark);
    },
    focusElementById: function (elementId) {
        try {
            document.getElementById(elementId)?.focus({ preventScroll: true });
        } catch {
            // Ignore missing or unfocusable elements
        }
    },
    toggleFullscreen: function (elementId) {
        try {
            const el = elementId ? document.getElementById(elementId) : document.documentElement;
            if (!el) return;
            if (!document.fullscreenElement) {
                if (document.fullscreenEnabled === false) return;
                el.requestFullscreen?.().catch(() => {});
            } else {
                document.exitFullscreen?.().catch(() => {});
            }
        } catch {
            // Ignore unsupported fullscreen environments
        }
    },
    copyText: function (text) {
        return this.copyToClipboard(text);
    },
    copyToClipboard: async function (text) {
        if (text == null) return false;
        const str = String(text);
        if (!str) return false;
        try {
            if (window.isSecureContext && navigator.clipboard && typeof navigator.clipboard.writeText === 'function') {
                await navigator.clipboard.writeText(str);
                return true;
            }
        } catch {
            // Fallback below for HTTP LAN / restricted contexts
        }

        const previousFocus = document.activeElement;
        const ta = document.createElement('textarea');
        try {
            ta.value = str;
            ta.setAttribute('readonly', '');
            ta.style.position = 'fixed';
            ta.style.top = '-9999px';
            ta.style.left = '-9999px';
            ta.style.opacity = '0';
            ta.style.pointerEvents = 'none';
            document.body.appendChild(ta);
            ta.focus();
            ta.select();
            ta.setSelectionRange(0, str.length);
            return !!document.execCommand('copy');
        } catch {
            return false;
        } finally {
            ta.remove();
            previousFocus?.focus?.({ preventScroll: true });
        }
    },
    _extractFileName: function (contentDisposition, fallbackFileName, url) {
        const cd = contentDisposition || '';
        const utf8Match = /filename\*=UTF-8''([^;\r\n]+)/i.exec(cd);
        const asciiMatch = /filename="?([^";\r\n]+)"?/i.exec(cd);
        let raw = '';
        if (utf8Match && utf8Match[1]) {
            try { raw = decodeURIComponent(utf8Match[1]); } catch { raw = utf8Match[1]; }
        } else if (asciiMatch && asciiMatch[1]) {
            raw = asciiMatch[1];
        } else if (fallbackFileName) {
            raw = fallbackFileName;
        } else if (typeof url === 'string') {
            if (/\/pdf(\?|$)/i.test(url)) raw = 'SmartCampus_Report.pdf';
            else if (/\/(excel|xlsx)(\?|$)/i.test(url)) raw = 'SmartCampus_Report.xlsx';
            else if (/\/installer\//i.test(url)) raw = 'SmartCampus-Agent.exe';
        }
        const safe = (raw || 'download.bin').replace(/[/\\]+/g, '_').trim();
        return safe || 'download.bin';
    },
    _saveBlob: function (blob, fileName) {
        const objUrl = URL.createObjectURL(blob);
        const a = document.createElement('a');
        a.href = objUrl;
        a.download = fileName;
        a.setAttribute('data-enhance-nav', 'false');
        a.style.display = 'none';
        document.body.appendChild(a);
        a.click();
        setTimeout(() => {
            try { if (a.parentNode) a.parentNode.removeChild(a); } catch { /* ignore */ }
        }, 250);
        setTimeout(() => {
            try { URL.revokeObjectURL(objUrl); } catch { /* ignore */ }
        }, 15000);
    },
    _readErrorText: async function (resp) {
        let errMsg = `HTTP ${resp.status}`;
        try {
            const text = await resp.text();
            if (text) {
                try {
                    const json = JSON.parse(text);
                    errMsg = json.error || json.title || text;
                } catch {
                    errMsg = text.length > 300 ? text.slice(0, 300) : text;
                }
            }
        } catch { /* ignore body read error */ }
        return errMsg;
    },
    downloadFile: async function (url, fallbackFileName) {
        if (typeof url !== 'string' || !/^\/(?!\/)/.test(url)) {
            return { ok: false, status: 400, fileName: '', error: 'URL tải xuống không hợp lệ.' };
        }
        try {
            const resp = await fetch(url, {
                method: 'GET',
                credentials: 'same-origin',
                cache: 'no-store'
            });

            if (!resp.ok) {
                const errMsg = await this._readErrorText(resp);
                return { ok: false, status: resp.status, fileName: '', error: errMsg };
            }

            const ct = (resp.headers.get('content-type') || '').toLowerCase();
            if (ct.includes('text/html') || (resp.redirected && (resp.url || '').toLowerCase().includes('/account/'))) {
                return {
                    ok: false,
                    status: 401,
                    fileName: '',
                    error: 'Phiên đăng nhập đã hết hạn hoặc không đủ quyền — vui lòng tải lại trang và đăng nhập lại.'
                };
            }

            const blob = await resp.blob();
            if (!blob || blob.size === 0) {
                return { ok: false, status: resp.status, fileName: '', error: 'Tệp xuất ra bị rỗng (0 byte).' };
            }

            const fileName = this._extractFileName(resp.headers.get('content-disposition'), fallbackFileName, url);
            this._saveBlob(blob, fileName);
            return { ok: true, status: resp.status, fileName: fileName, error: '' };
        } catch (err) {
            return {
                ok: false,
                status: 0,
                fileName: '',
                error: (err && err.message) ? err.message : 'Lỗi kết nối máy chủ khi tải tệp.'
            };
        }
    },
    triggerDownload: async function (url) {
        const res = await this.downloadFile(url);
        return !!(res && res.ok);
    },
    postFormDownload: async function (url, fields, fallbackFileName) {
        if (typeof url !== 'string' || !/^\/(?!\/)/.test(url)) {
            return { ok: false, status: 400, fileName: '', error: 'URL tải xuống không hợp lệ.' };
        }
        try {
            const params = new URLSearchParams();
            if (fields && typeof fields === 'object') {
                for (const [k, v] of Object.entries(fields)) {
                    if (v != null) params.append(k, String(v));
                }
            }

            const resp = await fetch(url, {
                method: 'POST',
                credentials: 'same-origin',
                cache: 'no-store',
                headers: { 'Content-Type': 'application/x-www-form-urlencoded;charset=UTF-8' },
                body: params.toString()
            });

            if (!resp.ok) {
                const errMsg = await this._readErrorText(resp);
                return { ok: false, status: resp.status, fileName: '', error: errMsg };
            }

            const ct = (resp.headers.get('content-type') || '').toLowerCase();
            if (ct.includes('text/html') || (resp.redirected && (resp.url || '').toLowerCase().includes('/account/'))) {
                return {
                    ok: false,
                    status: 401,
                    fileName: '',
                    error: 'Phiên đăng nhập đã hết hạn hoặc không đủ quyền — vui lòng đăng nhập lại.'
                };
            }

            const blob = await resp.blob();
            if (!blob || blob.size === 0) {
                return { ok: false, status: resp.status, fileName: '', error: 'Tệp tải về bị rỗng (0 byte).' };
            }

            const fileName = this._extractFileName(resp.headers.get('content-disposition'), fallbackFileName || 'SmartCampus-Agent.exe', url);
            this._saveBlob(blob, fileName);
            return { ok: true, status: resp.status, fileName: fileName, error: '' };
        } catch (err) {
            return {
                ok: false,
                status: 0,
                fileName: '',
                error: (err && err.message) ? err.message : 'Lỗi kết nối khi tải tệp.'
            };
        }
    },
    submitForm: function (formId) {
        try {
            const form = document.getElementById(formId);
            if (!form || form.tagName !== 'FORM') return false;
            form.submit();
            return true;
        } catch {
            return false;
        }
    }
};
