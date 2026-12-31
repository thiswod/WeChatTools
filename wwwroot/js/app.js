(function () {
    'use strict';

    const $ = (sel, root = document) => root.querySelector(sel);
    const $$ = (sel, root = document) => Array.from(root.querySelectorAll(sel));
    const esc = (value) => String(value ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

    const store = {
        get(key, fallback) {
            try {
                const raw = localStorage.getItem('wct.' + key);
                return raw === null ? fallback : JSON.parse(raw);
            } catch { return fallback; }
        },
        set(key, value) {
            try { localStorage.setItem('wct.' + key, JSON.stringify(value)); } catch { /* ignore */ }
        },
        remove(key) {
            try { localStorage.removeItem('wct.' + key); } catch { /* ignore */ }
        }
    };

    let TOOLS = [];
    try { TOOLS = JSON.parse($('#tool-data')?.textContent || '[]'); } catch { TOOLS = []; }
    const toolById = new Map(TOOLS.map((t) => [t.id, t]));

    // ───────────────────────── Toast ─────────────────────────
    function toast(message, type = 'ok') {
        const host = $('#toasts');
        if (!host) return;
        const el = document.createElement('div');
        el.className = 'toast';
        el.dataset.type = type;
        const icon = type === 'warn' ? 'i-alert' : type === 'info' ? 'i-info' : 'i-check-circle';
        el.innerHTML = `<svg class="icon"><use href="#${icon}"></use></svg><span>${esc(message)}</span>`;
        host.appendChild(el);
        setTimeout(() => {
            el.classList.add('is-leaving');
            setTimeout(() => el.remove(), 220);
        }, 2400);
    }

    function formatBytes(bytes) {
        const n = Number(bytes) || 0;
        if (n < 1024) return n + ' B';
        if (n < 1024 * 1024) return (n / 1024).toFixed(1) + ' KB';
        if (n < 1024 * 1024 * 1024) return (n / 1024 / 1024).toFixed(1) + ' MB';
        return (n / 1024 / 1024 / 1024).toFixed(2) + ' GB';
    }

    function recallBeep() {
        if (store.get('recallSound', true) === false) return;
        try {
            const Ctx = window.AudioContext || window.webkitAudioContext;
            if (!Ctx) return;
            const ctx = new Ctx();
            const osc = ctx.createOscillator();
            const gain = ctx.createGain();
            osc.type = 'sine';
            osc.frequency.value = 880;
            gain.gain.setValueAtTime(0.0001, ctx.currentTime);
            gain.gain.exponentialRampToValueAtTime(0.18, ctx.currentTime + 0.02);
            gain.gain.exponentialRampToValueAtTime(0.0001, ctx.currentTime + 0.35);
            osc.connect(gain);
            gain.connect(ctx.destination);
            osc.start();
            osc.stop(ctx.currentTime + 0.36);
            osc.onended = () => { try { ctx.close(); } catch { /* ignore */ } };
        } catch { /* ignore */ }
    }

    function ensureNotifyPermission() {
        if (!('Notification' in window)) return Promise.resolve(false);
        if (Notification.permission === 'granted') return Promise.resolve(true);
        if (Notification.permission === 'denied') return Promise.resolve(false);
        try {
            return Notification.requestPermission().then((p) => p === 'granted').catch(() => false);
        } catch { return Promise.resolve(false); }
    }

    // ───────────────────────── 主题 ─────────────────────────
    const media = window.matchMedia('(prefers-color-scheme: dark)');

    function themePref() {
        const pref = store.get('theme', 'light');
        return ['light', 'dark', 'system'].includes(pref) ? pref : 'light';
    }

    function resolveTheme(pref) {
        return pref === 'system' ? (media.matches ? 'dark' : 'light') : pref;
    }

    function applyTheme(pref) {
        const resolved = resolveTheme(pref);
        document.documentElement.dataset.theme = resolved;
        document.documentElement.style.colorScheme = resolved;
        $$('#themeOptions .theme-option').forEach((btn) => {
            btn.classList.toggle('is-active', btn.dataset.themeValue === pref);
        });
    }

    function setTheme(pref) {
        store.set('theme', pref);
        applyTheme(pref);
    }

    media.addEventListener('change', () => {
        if (themePref() === 'system') applyTheme('system');
    });

    applyTheme(themePref());

    $('#themeToggle')?.addEventListener('click', () => {
        const next = document.documentElement.dataset.theme === 'dark' ? 'light' : 'dark';
        setTheme(next);
    });

    // ───────────────────────── 密度 ─────────────────────────
    function densityPref() {
        return store.get('density', 'comfortable') === 'compact' ? 'compact' : 'comfortable';
    }

    function applyDensity(value) {
        document.documentElement.dataset.density = value;
        $$('#densityOptions button').forEach((btn) => {
            btn.classList.toggle('is-active', btn.dataset.densityValue === value);
        });
    }

    function setDensity(value) {
        store.set('density', value);
        applyDensity(value);
    }

    applyDensity(densityPref());

    // ───────────────────────── 收藏 ─────────────────────────
    function getFavs() {
        const value = store.get('favorites', []);
        return Array.isArray(value) ? value.filter((id) => typeof id === 'string' && toolById.has(id)) : [];
    }

    function syncFavUI() {
        const favs = getFavs();
        $$('[data-fav]').forEach((btn) => {
            const on = favs.includes(btn.dataset.fav);
            btn.classList.toggle('is-active', on);
            btn.setAttribute('aria-pressed', on ? 'true' : 'false');
            const label = btn.querySelector('[data-fav-label]');
            if (label) label.textContent = on ? '已收藏' : '收藏';
            if (btn.classList.contains('fav-btn')) btn.title = on ? '取消收藏' : '收藏';
        });
        $$('[data-stat="favorites"]').forEach((el) => { el.textContent = favs.length; });
        $$('[data-stat="favorites-pill"]').forEach((el) => { el.textContent = favs.length + ' 个工具'; });
        $$('[data-count="favorites"]').forEach((el) => { el.textContent = favs.length; });
    }

    function toggleFav(id) {
        const tool = toolById.get(id);
        if (!tool) return;
        const favs = getFavs();
        const on = !favs.includes(id);
        store.set('favorites', on ? [...favs, id] : favs.filter((x) => x !== id));
        syncFavUI();
        toast(on ? `已收藏「${tool.name}」` : `已取消收藏「${tool.name}」`, on ? 'ok' : 'info');
        document.dispatchEvent(new CustomEvent('wct:fav', { detail: { id, on } }));
    }

    document.addEventListener('click', (event) => {
        const btn = event.target.closest('[data-fav]');
        if (!btn) return;
        event.preventDefault();
        event.stopPropagation();
        toggleFav(btn.dataset.fav);
    });

    // ───────────────────────── 最近使用 ─────────────────────────
    function getRecents() {
        const value = store.get('recents', []);
        return Array.isArray(value)
            ? value.filter((item) => item && typeof item.id === 'string' && toolById.has(item.id))
            : [];
    }

    function syncRecentCounts() {
        const count = getRecents().length;
        $$('[data-stat="recents"]').forEach((el) => { el.textContent = count; });
        $$('[data-count="recents"]').forEach((el) => { el.textContent = count; });
    }

    function recordRecent(id) {
        if (!toolById.has(id)) return;
        const list = getRecents().filter((item) => item.id !== id);
        list.unshift({ id, at: Date.now() });
        store.set('recents', list.slice(0, 12));
        syncRecentCounts();
    }

    function timeAgo(ts) {
        const diff = Date.now() - ts;
        if (diff < 60 * 1000) return '刚刚';
        if (diff < 60 * 60 * 1000) return Math.floor(diff / 60000) + ' 分钟前';
        if (diff < 24 * 60 * 60 * 1000) return Math.floor(diff / 3600000) + ' 小时前';
        const date = new Date(ts);
        const now = new Date();
        const pad = (n) => String(n).padStart(2, '0');
        if (date.getFullYear() === now.getFullYear()) {
            return `${date.getMonth() + 1}月${date.getDate()}日 ${pad(date.getHours())}:${pad(date.getMinutes())}`;
        }
        return `${date.getFullYear()}年${date.getMonth() + 1}月${date.getDate()}日`;
    }

    // ───────────────────────── 工具卡片渲染（JS 版） ─────────────────────────
    function renderToolCard(tool) {
        const searchText = [tool.name, tool.summary, tool.categoryName, (tool.tags || []).join(' ')].join(' ').toLowerCase();
        return `
<article class="tool-card" data-accent="${esc(tool.accent)}" data-tool-id="${esc(tool.id)}" data-category="${esc(tool.category)}" data-search="${esc(searchText)}">
    <div class="tool-card-top">
        <span class="icon-tile"><svg class="icon"><use href="#${esc(tool.icon)}"></use></svg></span>
        <button class="fav-btn" type="button" data-fav="${esc(tool.id)}" aria-label="收藏 ${esc(tool.name)}" aria-pressed="false" title="收藏">
            <svg class="icon"><use href="#i-star"></use></svg>
        </button>
    </div>
    <div class="tool-card-main">
        <h3 class="tool-card-title">
            <a href="/tools/${esc(tool.id)}">${esc(tool.name)}</a>
            ${tool.hot ? '<span class="badge badge-hot"><svg class="icon"><use href="#i-flame"></use></svg>热门</span>' : ''}
        </h3>
        <p class="tool-card-desc">${esc(tool.summary)}</p>
    </div>
    <div class="tool-card-foot">
        <span class="tool-card-cat"><i class="dot"></i>${esc(tool.categoryName)}</span>
        <span class="tool-card-go">打开<svg class="icon"><use href="#i-arrow-right"></use></svg></span>
    </div>
</article>`;
    }

    // ───────────────────────── 微信状态 ─────────────────────────
    function applyWeChatStatus(status) {
        if (!status) return;
        const stateText = status.running ? '运行中' : status.installed ? '未运行' : '未安装';
        const stateClass = status.running ? 'is-online' : status.installed ? 'is-offline' : 'is-missing';

        $$('[data-wx-field]').forEach((el) => {
            const field = el.dataset.wxField;
            if (field === 'state') {
                el.textContent = stateText;
                el.classList.remove('is-online', 'is-offline', 'is-missing');
                el.classList.add(stateClass);
            } else if (field === 'version') {
                el.textContent = status.version || '—';
            } else if (field === 'edition') {
                el.textContent = status.edition || '未检测到';
            } else if (field === 'path') {
                el.textContent = status.installPath || '未检测到';
            } else if (field === 'dataPath') {
                el.textContent = status.dataPath || '未检测到';
            } else if (field === 'processCount') {
                el.textContent = (status.processCount || 0) + ' 个进程';
            }
        });

        const pill = $('#wxPill');
        if (pill) {
            pill.classList.remove('is-online', 'is-offline', 'is-missing');
            pill.classList.add(stateClass);
            const text = $('.wx-pill-text', pill);
            if (text) text.textContent = status.running ? '微信运行中' : status.installed ? '微信未运行' : '未检测到微信';
            let ver = $('.wx-pill-ver', pill);
            if (status.version) {
                if (!ver) {
                    ver = document.createElement('span');
                    ver.className = 'wx-pill-ver';
                    pill.insertBefore(ver, pill.querySelector('.icon-xs'));
                }
                ver.textContent = status.version;
            } else if (ver) {
                ver.remove();
            }
        }
    }

    async function refreshWeChatStatus(button) {
        if (button) button.disabled = true;
        try {
            const response = await fetch('/api/wechat/status?refresh=true', { headers: { 'Accept': 'application/json' } });
            if (!response.ok) throw new Error('request failed');
            const status = await response.json();
            applyWeChatStatus(status);
            toast('已重新检测微信环境', 'ok');
        } catch {
            toast('检测失败，请确认本机服务正在运行', 'warn');
        } finally {
            if (button) button.disabled = false;
        }
    }

    document.addEventListener('click', (event) => {
        const btn = event.target.closest('[data-wx-refresh]');
        if (btn) refreshWeChatStatus(btn);
    });

    const wxWrap = $('#wxWrap');
    const wxPill = $('#wxPill');
    const wxPop = $('#wxPop');

    wxPill?.addEventListener('click', (event) => {
        event.stopPropagation();
        const open = wxPop.hidden;
        wxPop.hidden = !open;
        wxPill.setAttribute('aria-expanded', open ? 'true' : 'false');
    });

    document.addEventListener('click', (event) => {
        if (!wxPop || wxPop.hidden) return;
        if (!wxWrap.contains(event.target)) {
            wxPop.hidden = true;
            wxPill.setAttribute('aria-expanded', 'false');
        }
    });

    // ───────────────────────── 侧边栏 / 顶栏 ─────────────────────────
    function closeSidebar() {
        document.body.classList.remove('sidebar-open');
    }

    document.addEventListener('click', (event) => {
        if (event.target.closest('[data-sidebar-toggle]')) {
            document.body.classList.toggle('sidebar-open');
        } else if (event.target.closest('[data-sidebar-close]')) {
            closeSidebar();
        }
    });

    const topbar = $('#topbar');
    if (topbar) {
        const onScroll = () => topbar.classList.toggle('is-scrolled', window.scrollY > 4);
        window.addEventListener('scroll', onScroll, { passive: true });
        onScroll();
    }

    // ───────────────────────── 命令面板 ─────────────────────────
    const paletteOverlay = $('#paletteOverlay');
    const paletteInput = $('#paletteInput');
    const paletteList = $('#paletteList');
    let paletteItems = [];
    let paletteIndex = 0;

    function renderPalette(query = '') {
        const tokens = query.trim().toLowerCase().split(/\s+/).filter(Boolean);
        paletteItems = TOOLS.filter((tool) => {
            if (!tokens.length) return true;
            const haystack = [tool.name, tool.summary, tool.categoryName, (tool.tags || []).join(' ')].join(' ').toLowerCase();
            return tokens.every((token) => haystack.includes(token));
        });
        paletteIndex = 0;

        if (!paletteItems.length) {
            paletteList.innerHTML = '<div class="palette-empty">没有找到匹配的工具，换个关键词试试</div>';
            return;
        }

        paletteList.innerHTML = paletteItems.map((tool, index) => `
<a class="palette-item${index === 0 ? ' is-active' : ''}" href="/tools/${esc(tool.id)}" data-index="${index}" data-accent="${esc(tool.accent)}" role="option">
    <span class="icon-tile icon-tile-sm"><svg class="icon"><use href="#${esc(tool.icon)}"></use></svg></span>
    <span class="palette-item-main">
        <strong>${esc(tool.name)}${tool.hot ? ' <span class="badge badge-hot"><svg class="icon"><use href="#i-flame"></use></svg>热门</span>' : ''}</strong>
        <span>${esc(tool.categoryName)} · ${esc(tool.summary)}</span>
    </span>
    <svg class="icon icon-enter"><use href="#i-arrow-right"></use></svg>
</a>`).join('');
    }

    function setPaletteIndex(next) {
        if (!paletteItems.length) return;
        paletteIndex = (next + paletteItems.length) % paletteItems.length;
        $$('.palette-item', paletteList).forEach((el, index) => {
            el.classList.toggle('is-active', index === paletteIndex);
            if (index === paletteIndex) el.scrollIntoView({ block: 'nearest' });
        });
    }

    function openPalette() {
        if (!paletteOverlay) return;
        paletteOverlay.hidden = false;
        document.body.style.overflow = 'hidden';
        if (paletteInput) {
            paletteInput.value = '';
            renderPalette('');
            requestAnimationFrame(() => paletteInput.focus());
        }
    }

    function closePalette() {
        if (!paletteOverlay || paletteOverlay.hidden) return;
        paletteOverlay.hidden = true;
        document.body.style.overflow = '';
    }

    document.addEventListener('click', (event) => {
        if (event.target.closest('[data-palette-open]')) openPalette();
    });

    paletteOverlay?.addEventListener('mousedown', (event) => {
        if (event.target === paletteOverlay) closePalette();
    });

    paletteInput?.addEventListener('input', () => renderPalette(paletteInput.value));

    paletteList?.addEventListener('mousemove', (event) => {
        const item = event.target.closest('.palette-item');
        if (!item) return;
        const index = Number(item.dataset.index);
        if (index !== paletteIndex) setPaletteIndex(index);
    });

    document.addEventListener('keydown', (event) => {
        const key = event.key.toLowerCase();
        if ((event.ctrlKey || event.metaKey) && key === 'k') {
            event.preventDefault();
            if (paletteOverlay && !paletteOverlay.hidden) closePalette();
            else openPalette();
            return;
        }
        if (!paletteOverlay || paletteOverlay.hidden) return;
        if (event.key === 'Escape') {
            event.preventDefault();
            closePalette();
        } else if (event.key === 'ArrowDown') {
            event.preventDefault();
            setPaletteIndex(paletteIndex + 1);
        } else if (event.key === 'ArrowUp') {
            event.preventDefault();
            setPaletteIndex(paletteIndex - 1);
        } else if (event.key === 'Enter') {
            const active = $('.palette-item.is-active', paletteList);
            if (active) {
                event.preventDefault();
                window.location.href = active.getAttribute('href');
            }
        }
    });

    // ───────────────────────── 工作台 ─────────────────────────
    function renderRecentStrip() {
        const section = $('#recentSection');
        const strip = $('#recentStrip');
        if (!section || !strip) return;
        const recents = getRecents().slice(0, 4);
        if (!recents.length) {
            section.hidden = true;
            return;
        }
        strip.innerHTML = recents.map((item) => {
            const tool = toolById.get(item.id);
            return `
<a class="recent-card" href="/tools/${esc(tool.id)}" data-accent="${esc(tool.accent)}">
    <span class="icon-tile"><svg class="icon"><use href="#${esc(tool.icon)}"></use></svg></span>
    <div>
        <strong>${esc(tool.name)}</strong>
        <span>${esc(tool.categoryName)} · ${esc(timeAgo(item.at))}</span>
    </div>
    <svg class="icon recent-arrow"><use href="#i-arrow-right"></use></svg>
</a>`;
        }).join('');
        section.hidden = false;
    }

    // ───────────────────────── 全部工具 ─────────────────────────
    function initCatalog() {
        const body = $('#catalogBody');
        if (!body) return;

        const searchInput = $('#catalogSearch');
        const clearBtn = $('#catalogClear');
        const countEl = $('#catalogCount');
        const emptyEl = $('#catalogEmpty');
        const resetBtn = $('#catalogReset');
        const chips = $$('#categoryChips .chip');
        const groups = $$('.catalog-group', body);
        const cards = $$('.tool-card', body);
        const params = new URLSearchParams(window.location.search);
        let activeCategory = params.get('category') || 'all';
        if (!chips.some((chip) => chip.dataset.cat === activeCategory)) activeCategory = 'all';

        function applyView(view) {
            body.classList.toggle('view-list', view === 'list');
            $$('.view-toggle button').forEach((btn) => btn.classList.toggle('is-active', btn.dataset.view === view));
        }

        applyView(store.get('view', 'grid') === 'list' ? 'list' : 'grid');

        $$('.view-toggle button').forEach((btn) => {
            btn.addEventListener('click', () => {
                store.set('view', btn.dataset.view);
                applyView(btn.dataset.view);
            });
        });

        function applyFilter() {
            const query = (searchInput?.value || '').trim().toLowerCase();
            const tokens = query.split(/\s+/).filter(Boolean);
            let visibleTotal = 0;

            groups.forEach((group) => {
                const groupId = group.dataset.group;
                const groupCards = $$('.tool-card', group);
                let visibleInGroup = 0;

                groupCards.forEach((card) => {
                    const matchesCategory = activeCategory === 'all' || card.dataset.category === activeCategory;
                    const haystack = card.dataset.search || '';
                    const matchesQuery = tokens.every((token) => haystack.includes(token));
                    const show = matchesCategory && matchesQuery;
                    card.hidden = !show;
                    if (show) visibleInGroup++;
                });

                group.classList.toggle('is-hidden', visibleInGroup === 0);
                visibleTotal += visibleInGroup;
            });

            chips.forEach((chip) => chip.classList.toggle('is-active', chip.dataset.cat === activeCategory));
            if (clearBtn) clearBtn.hidden = !query;
            if (countEl) countEl.textContent = query ? `找到 ${visibleTotal} 个工具` : `共 ${visibleTotal} 个工具`;
            if (emptyEl) emptyEl.hidden = visibleTotal !== 0;

            // 侧边栏分类高亮
            const navTools = $('[data-nav-tools]');
            const catLinks = $$('[data-cat-link]');
            if (navTools) navTools.classList.toggle('is-active', activeCategory === 'all');
            catLinks.forEach((link) => link.classList.toggle('is-active', link.dataset.catLink === activeCategory));

            const url = new URL(window.location.href);
            if (activeCategory === 'all') url.searchParams.delete('category');
            else url.searchParams.set('category', activeCategory);
            window.history.replaceState(null, '', url);
        }

        chips.forEach((chip) => {
            chip.addEventListener('click', () => {
                activeCategory = chip.dataset.cat;
                applyFilter();
            });
        });

        searchInput?.addEventListener('input', applyFilter);
        clearBtn?.addEventListener('click', () => {
            if (searchInput) {
                searchInput.value = '';
                searchInput.focus();
            }
            applyFilter();
        });
        resetBtn?.addEventListener('click', () => {
            activeCategory = 'all';
            if (searchInput) searchInput.value = '';
            applyFilter();
        });

        applyFilter();
    }

    // ───────────────────────── 我的收藏 ─────────────────────────
    function initFavoritesPage() {
        const grid = $('#favoritesGrid');
        if (!grid) return;
        const empty = $('#favoritesEmpty');

        function render() {
            const favs = getFavs();
            const tools = favs.map((id) => toolById.get(id)).filter(Boolean);
            grid.innerHTML = tools.map(renderToolCard).join('');
            grid.hidden = tools.length === 0;
            if (empty) empty.hidden = tools.length !== 0;
            syncFavUI();
        }

        document.addEventListener('wct:fav', render);
        render();
    }

    // ───────────────────────── 最近使用 ─────────────────────────
    function initRecentsPage() {
        const list = $('#recentsList');
        if (!list) return;
        const empty = $('#recentsEmpty');
        const clearBtn = $('#clearRecents');

        function render() {
            const recents = getRecents();
            list.innerHTML = recents.map((item) => {
                const tool = toolById.get(item.id);
                return `
<a class="recent-row" href="/tools/${esc(tool.id)}" data-accent="${esc(tool.accent)}">
    <span class="icon-tile"><svg class="icon"><use href="#${esc(tool.icon)}"></use></svg></span>
    <div class="recent-row-main">
        <strong>${esc(tool.name)}</strong>
        <p>${esc(tool.summary)}</p>
    </div>
    <div class="recent-row-meta">
        <span class="cat-tag"><i class="dot"></i>${esc(tool.categoryName)}</span>
        <span>${esc(timeAgo(item.at))}</span>
    </div>
    <svg class="icon"><use href="#i-chevron-right"></use></svg>
</a>`;
            }).join('');
            list.hidden = recents.length === 0;
            if (empty) empty.hidden = recents.length !== 0;
            if (clearBtn) clearBtn.disabled = recents.length === 0;
            syncRecentCounts();
        }

        clearBtn?.addEventListener('click', () => {
            store.set('recents', []);
            render();
            toast('已清空最近使用记录', 'info');
        });

        render();
    }

    // ───────────────────────── 设置 ─────────────────────────
    function initSettingsPage() {
        const themeOptions = $('#themeOptions');
        if (themeOptions) {
            themeOptions.addEventListener('click', (event) => {
                const btn = event.target.closest('.theme-option');
                if (!btn) return;
                setTheme(btn.dataset.themeValue);
                toast('已切换主题', 'ok');
            });
        }

        const densityOptions = $('#densityOptions');
        if (densityOptions) {
            densityOptions.addEventListener('click', (event) => {
                const btn = event.target.closest('button[data-density-value]');
                if (!btn) return;
                setDensity(btn.dataset.densityValue);
                toast('已更新卡片密度', 'ok');
            });
        }

        document.addEventListener('click', (event) => {
            const btn = event.target.closest('[data-clear]');
            if (!btn) return;
            const kind = btn.dataset.clear;
            if (kind === 'favorites') {
                store.set('favorites', []);
                syncFavUI();
                toast('已清除收藏记录', 'info');
            } else if (kind === 'recents') {
                store.set('recents', []);
                syncRecentCounts();
                toast('已清除最近使用记录', 'info');
            } else if (kind === 'settings') {
                store.remove('theme');
                store.remove('density');
                store.remove('recallNotify');
                store.remove('recallSound');
                applyTheme('light');
                applyDensity('comfortable');
                $$('[data-setting-toggle]').forEach((el) => { el.checked = true; });
                toast('已重置界面设置', 'info');
            }
        });

        const settingToggles = $$('[data-setting-toggle]');
        settingToggles.forEach((el) => {
            const key = el.dataset.settingToggle;
            el.checked = store.get(key, true) !== false;
            el.addEventListener('change', () => {
                store.set(key, el.checked);
                if (key === 'recallNotify' && el.checked) ensureNotifyPermission();
                toast(el.checked ? '已开启提醒' : '已关闭提醒', 'ok');
            });
        });

        $('[data-notify-test]')?.addEventListener('click', async () => {
            recallBeep();
            const ok = await ensureNotifyPermission();
            if (!ok) {
                toast('未获得浏览器通知权限，仅播放提示音', 'warn');
                return;
            }
            try {
                new Notification('撤回提醒 · 测试', { body: '这是一条测试通知，捕获到撤回时会这样提醒你' });
                toast('已发送测试提醒', 'ok');
            } catch {
                toast('发送测试提醒失败', 'warn');
            }
        });

        const cacheSizeEl = $('[data-cache-size]');
        const loadCacheUsage = async () => {
            if (!cacheSizeEl) return;
            try {
                const resp = await fetch('/api/cache/usage');
                const data = await resp.json();
                cacheSizeEl.textContent = data.ok ? formatBytes(data.bytes) + ' · ' + (data.files || 0) + ' 个文件' : '无法读取';
            } catch {
                cacheSizeEl.textContent = '无法读取';
            }
        };
        loadCacheUsage();
        $('[data-cache-clear]')?.addEventListener('click', async () => {
            if (!window.confirm('清理解密缓存？清理后下次运行需要重新解密数据库。')) return;
            try {
                const resp = await fetch('/api/cache/clear', { method: 'POST' });
                const data = await resp.json().catch(() => ({}));
                if (resp.ok && data.ok) {
                    toast('已清理解密缓存', 'info');
                    loadCacheUsage();
                } else {
                    toast(data.error || '清理失败', 'warn');
                }
            } catch { toast('清理失败', 'warn'); }
        });
    }

    // ───────────────────────── 工具工作台 ─────────────────────────
    function initWorkbench() {
        const runBtn = $('#runTool');
        if (!runBtn) return;

        const demoEl = $('#tool-demo');
        let demo = {};
        try { demo = JSON.parse(demoEl?.textContent || '{}'); } catch { demo = {}; }

        const implemented = runBtn.dataset.implemented === 'true';
        const toolId = document.body.dataset.toolId;
        const form = $('#toolForm');
        const statusEl = $('#runStatus');
        const logEl = $('#runLog');
        const emptyEl = $('#logEmpty');
        const progress = $('#runProgress');
        const bar = $('#runProgressBar');
        const resultEl = $('#runResult');
        const resultTitle = $('#resultTitle');
        const resultLines = $('#resultLines');
        const resultHtml = $('#resultHtml');
        const livePanel = $('#livePanel');
        const liveFeed = $('#liveFeed');
        const liveTitle = $('#liveTitle');
        const liveSubtitle = $('#liveSubtitle');
        const liveCount = $('#liveCount');
        const liveFoot = $('#liveFoot');
        const liveTotal = $('#liveTotal');
        const livePage = $('#livePage');
        const livePrev = $('#livePrev');
        const liveNext = $('#liveNext');
        const recallSearch = $('#recallSearch');
        const recallClear = $('#recallClear');
        const copyBtn = $('#copyLog');
        const resetFieldsBtn = $('#resetFields');
        const stopBtn = $('#stopTool');
        const runLabel = runBtn.querySelector('span');

        let running = false;
        let timers = [];
        let logLines = [];
        let eventSource = null;
        let currentJobId = null;
        let replaying = false;
        let recallPage = 1;
        let recallTotal = 0;
        let recallHistoryTimer = null;
        let recallAudio = null;
        let recallAudioBtn = null;
        let recallQuery = '';
        let recallSearchTimer = null;
        let recallViewer = null;
        const recallPageSize = 10;

        function stopRecallAudio() {
            if (!recallAudio) return;
            recallAudio.pause();
            recallAudio = null;
            recallAudioBtn = null;
        }

        function syncRecallAudioBtn(btn, playing) {
            if (!btn) return;
            btn.classList.toggle('is-playing', playing);
            const use = btn.querySelector('use');
            if (use) use.setAttribute('href', playing ? '#i-pause' : '#i-play');
        }

        function ensureViewer() {
            if (recallViewer) return recallViewer;
            const el = document.createElement('div');
            el.className = 'media-viewer';
            el.hidden = true;
            el.innerHTML = '<button class="media-viewer-close" type="button" aria-label="关闭"><svg class="icon"><use href="#i-x"></use></svg></button><div class="media-viewer-body"></div>';
            document.body.appendChild(el);
            el.addEventListener('click', (event) => {
                if (event.target === el || event.target.closest('.media-viewer-close')) closeViewer();
            });
            document.addEventListener('keydown', (event) => {
                if (event.key === 'Escape') closeViewer();
            });
            recallViewer = el;
            return el;
        }

        function closeViewer() {
            if (!recallViewer || recallViewer.hidden) return;
            recallViewer.hidden = true;
            const body = recallViewer.querySelector('.media-viewer-body');
            if (body) body.innerHTML = '';
        }

        function openViewer(kind, src, poster) {
            if (!src) return;
            const el = ensureViewer();
            const body = el.querySelector('.media-viewer-body');
            if (kind === 'video') {
                body.innerHTML = '<video controls autoplay playsinline' + (poster ? ' poster="' + esc(poster) + '"' : '') + ' src="' + esc(src) + '"></video>';
            } else {
                body.innerHTML = '<img src="' + esc(src) + '" alt="撤回内容预览">';
            }
            el.hidden = false;
        }

        function notifyRecall(ev) {
            if (store.get('recallNotify', true) === false) return;
            recallBeep();
            if (!('Notification' in window) || Notification.permission !== 'granted') return;
            try {
                const wrap = document.createElement('div');
                wrap.innerHTML = ev.html || '';
                const conv = wrap.querySelector('.recall-conv')?.textContent || '撤回提醒';
                const sender = wrap.querySelector('.recall-sender')?.textContent || '';
                const content = wrap.querySelector('.recall-content')?.textContent || '';
                const note = wrap.querySelector('.recall-note')?.textContent || '';
                const body = (sender ? sender + ' 撤回了一条消息：' : '') + content + (note ? ' ' + note.replace(/^\s*·\s*/, '') : '');
                const notification = new Notification('撤回提醒 · ' + conv, { body: body.slice(0, 180), tag: 'recall-' + conv });
                notification.onclick = () => { window.focus(); notification.close(); };
            } catch { /* ignore */ }
        }

        const clock = () => {
            const d = new Date();
            return [d.getHours(), d.getMinutes(), d.getSeconds()].map((n) => String(n).padStart(2, '0')).join(':');
        };

        function appendLog(text, level, time) {
            const line = document.createElement('div');
            const cls = level === 'ok' ? ' is-ok' : level === 'warn' ? ' is-warn' : level === 'error' ? ' is-error' : '';
            line.className = 'log-line' + cls;
            const stamp = time || clock();
            line.innerHTML = `<span class="log-time">${esc(stamp)}</span><span class="log-tag">›</span><span class="log-text">${esc(text)}</span>`;
            logEl.appendChild(line);
            logEl.scrollTop = logEl.scrollHeight;
            logLines.push(`[${stamp}] ${text}`);
        }

        function setStatus(state, text) {
            if (!statusEl) return;
            statusEl.dataset.state = state;
            statusEl.textContent = text;
        }

        function closeStream() {
            if (eventSource) {
                eventSource.close();
                eventSource = null;
            }
        }

        function resetOutput() {
            timers.forEach((timer) => clearTimeout(timer));
            timers = [];
            closeStream();
            running = false;
            currentJobId = null;
            logLines = [];
            $$('.log-line', logEl).forEach((node) => node.remove());
            if (emptyEl) emptyEl.hidden = false;
            if (resultEl) resultEl.hidden = true;
            if (resultHtml) {
                resultHtml.hidden = true;
                resultHtml.innerHTML = '';
            }
            stopRecallAudio();
            if (liveFeed) liveFeed.innerHTML = '';
            if (liveCount) liveCount.textContent = '0 条';
            if (livePanel) livePanel.hidden = true;
            recallPage = 1;
            recallTotal = 0;
            recallQuery = '';
            if (recallSearch) recallSearch.value = '';
            updateLivePager();
            if (livePanel && livePanel.dataset.history === 'recall') loadRecallPage(1);
            if (progress) progress.hidden = true;
            if (bar) bar.style.width = '0%';
            setStatus('idle', '待运行');
            runBtn.disabled = false;
            runBtn.classList.remove('is-running');
            if (runLabel) runLabel.textContent = runBtn.dataset.action || '运行';
            if (stopBtn) stopBtn.hidden = true;
        }

        function showResult(title, lines, html) {
            if (resultTitle) resultTitle.textContent = title || '运行完成';
            if (resultLines) resultLines.innerHTML = (lines || []).map((item) => `<li>${esc(item)}</li>`).join('');
            if (resultHtml) {
                if (html) {
                    resultHtml.innerHTML = html;
                    resultHtml.hidden = false;
                    if (livePanel) livePanel.hidden = true;
                    stopRecallAudio();
                } else {
                    resultHtml.hidden = true;
                    resultHtml.innerHTML = '';
                }
            }
            if (resultEl) resultEl.hidden = false;
            paginateResultTables();
        }

        function paginateResultTables() {
            if (!resultHtml) return;
            $$('table[data-paginate]', resultHtml).forEach((table) => {
                const pageSize = Math.max(1, parseInt(table.dataset.paginate || '10', 10));
                const tbody = table.querySelector('tbody');
                if (!tbody) return;
                const rows = Array.from(tbody.querySelectorAll('tr'));
                if (rows.length <= pageSize) return;
                const totalPages = Math.ceil(rows.length / pageSize);
                let page = 1;
                const pager = document.createElement('div');
                pager.className = 'live-foot table-pager';
                pager.innerHTML = '<span class="live-total"></span><div class="live-pager"><button class="btn btn-ghost btn-sm" type="button" data-pg-prev>上一页</button><span class="live-page"></span><button class="btn btn-ghost btn-sm" type="button" data-pg-next>下一页</button></div>';
                const wrap = table.closest('.report-table-wrap');
                if (wrap && wrap.parentElement) wrap.parentElement.insertBefore(pager, wrap.nextSibling);
                const totalEl = pager.querySelector('.live-total');
                const pageEl = pager.querySelector('.live-page');
                const prevBtn = pager.querySelector('[data-pg-prev]');
                const nextBtn = pager.querySelector('[data-pg-next]');
                const apply = () => {
                    rows.forEach((row, index) => {
                        row.hidden = index < (page - 1) * pageSize || index >= page * pageSize;
                    });
                    if (totalEl) totalEl.textContent = '共 ' + rows.length + ' 条 · 每页 ' + pageSize + ' 条';
                    if (pageEl) pageEl.textContent = page + ' / ' + totalPages;
                    if (prevBtn) prevBtn.disabled = page <= 1;
                    if (nextBtn) nextBtn.disabled = page >= totalPages;
                };
                prevBtn?.addEventListener('click', () => { if (page > 1) { page--; apply(); } });
                nextBtn?.addEventListener('click', () => { if (page < totalPages) { page++; apply(); } });
                apply();
            });
        }

        function updateLivePager() {
            const historyMode = livePanel && livePanel.dataset.history === 'recall';
            if (recallClear) recallClear.hidden = !(historyMode && recallTotal > 0);
            if (!liveFoot) return;
            if (recallTotal <= 0) {
                liveFoot.hidden = true;
                return;
            }
            const pages = Math.max(1, Math.ceil(recallTotal / recallPageSize));
            liveFoot.hidden = false;
            const pagerEl = liveFoot.querySelector('.live-pager');
            if (pagerEl) pagerEl.style.display = pages <= 1 ? 'none' : '';
            if (liveTotal) liveTotal.textContent = '共 ' + recallTotal + ' 条 · 每页 ' + recallPageSize + ' 条';
            if (livePage) livePage.textContent = recallPage + ' / ' + pages;
            if (livePrev) livePrev.disabled = recallPage <= 1;
            if (liveNext) liveNext.disabled = recallPage >= pages;
        }

        async function loadRecallPage(page) {
            if (!livePanel || livePanel.dataset.history !== 'recall') return;
            if (recallSearch) recallSearch.hidden = false;
            const target = fieldValue('target') || '';
            try {
                const resp = await fetch('/api/recall/history?offset=' + ((page - 1) * recallPageSize) + '&limit=' + recallPageSize + '&target=' + encodeURIComponent(target) + '&q=' + encodeURIComponent(recallQuery));
                const data = await resp.json();
                if (!data.ok) return;
                recallTotal = Number(data.total) || 0;
                const pages = Math.max(1, Math.ceil(recallTotal / recallPageSize));
                recallPage = Math.min(Math.max(1, page), pages);
                if (recallTotal > 0) {
                    if (liveFeed) {
                        stopRecallAudio();
                        liveFeed.innerHTML = '';
                        (data.cards || []).forEach((html) => {
                            const wrap = document.createElement('div');
                            wrap.innerHTML = html;
                            if (wrap.firstElementChild) liveFeed.appendChild(wrap.firstElementChild);
                        });
                    }
                    if (liveTitle) liveTitle.textContent = '撤回记录';
                    if (liveSubtitle && !running) liveSubtitle.textContent = recallQuery ? '搜索「' + recallQuery + '」的结果' : '历史撤回记录按时间倒序显示，最新在前';
                    if (liveCount) liveCount.textContent = recallTotal + ' 条';
                    const resultVisible = resultEl && !resultEl.hidden && !running;
                    livePanel.hidden = resultVisible;
                } else if (!running) {
                    if (liveFeed) {
                        stopRecallAudio();
                        if (recallQuery) {
                            liveFeed.innerHTML = '<div class="live-empty">没有匹配的撤回记录</div>';
                            if (liveTitle) liveTitle.textContent = '撤回记录';
                            if (liveSubtitle) liveSubtitle.textContent = '搜索「' + recallQuery + '」的结果';
                            if (liveCount) liveCount.textContent = '0 条';
                            livePanel.hidden = false;
                        } else {
                            liveFeed.innerHTML = '';
                            livePanel.hidden = true;
                        }
                    }
                }
                updateLivePager();
            } catch { /* ignore history errors */ }
        }

        function initLivePanel(title, subtitle) {
            if (!livePanel) return;
            if (liveTitle) liveTitle.textContent = title || '实时记录';
            if (liveSubtitle) liveSubtitle.textContent = subtitle || '';
            if (liveFeed && !liveFeed.children.length) liveFeed.innerHTML = '<div class="live-empty">等待捕获记录…</div>';
            if (liveCount && recallTotal === 0) liveCount.textContent = '0 条';
            livePanel.hidden = false;
        }

        function addLiveItem(item) {
            if (!livePanel || !liveFeed) return;
            if (item.title && liveTitle) liveTitle.textContent = item.title;
            const wrap = document.createElement('div');
            wrap.innerHTML = item.html || '';
            const node = wrap.firstElementChild;
            if (!node) return;
            const empty = liveFeed.querySelector('.live-empty');
            if (empty) empty.remove();
            liveFeed.prepend(node);
            while (liveFeed.children.length > 200) liveFeed.lastElementChild.remove();
            if (liveCount) liveCount.textContent = (item.value ?? liveFeed.children.length) + ' 条';
            livePanel.hidden = false;
        }

        function handleLiveItem(ev) {
            if (typeof ev.at === 'number' && Date.now() - ev.at < 8000) notifyRecall(ev);
            const historyMode = livePanel && livePanel.dataset.history === 'recall';
            const saveOn = fieldValue('save') !== 'false';
            if (historyMode && saveOn) {
                if (recallPage === 1) {
                    if (recallHistoryTimer) clearTimeout(recallHistoryTimer);
                    recallHistoryTimer = setTimeout(() => {
                        recallHistoryTimer = null;
                        loadRecallPage(1);
                    }, 120);
                }
                return;
            }
            addLiveItem(ev);
        }

        function runDemo() {
            if (running) return;
            resetOutput();
            running = true;
            if (emptyEl) emptyEl.hidden = true;
            runBtn.disabled = true;
            runBtn.classList.add('is-running');
            if (runLabel) runLabel.textContent = '正在运行…';
            setStatus('running', '运行中');
            if (progress) progress.hidden = false;

            const logs = demo.logs || [];
            const total = Math.max(logs.length, 1);

            logs.forEach((line, index) => {
                const timer = setTimeout(() => {
                    appendLog(line, index === logs.length - 1 ? 'ok' : 'info');
                    if (bar) bar.style.width = Math.round(((index + 1) / total) * 100) + '%';

                    if (index === logs.length - 1) {
                        const finish = setTimeout(() => {
                            running = false;
                            runBtn.disabled = false;
                            runBtn.classList.remove('is-running');
                            if (runLabel) runLabel.textContent = demo.actionLabel || '运行';
                            setStatus('done', '已完成');
                            showResult(demo.resultTitle || '运行完成', demo.resultLines || [], null);
                            toast('演示运行完成', 'ok');
                        }, 420);
                        timers.push(finish);
                    }
                }, 320 + index * 520);
                timers.push(timer);
            });
        }

        function collectFields() {
            const fields = {};
            if (!form) return fields;
            $$('[name]', form).forEach((el) => {
                const name = el.name;
                if (!name || el.disabled) return;
                if (el.type === 'radio') {
                    if (el.checked) fields[name] = el.value;
                } else if (el.type === 'checkbox') {
                    fields[name] = el.checked ? 'true' : 'false';
                } else {
                    fields[name] = el.value;
                }
            });
            return fields;
        }

        function finishJob(status, message) {
            closeStream();
            running = false;
            currentJobId = null;
            runBtn.disabled = false;
            runBtn.classList.remove('is-running');
            if (runLabel) runLabel.textContent = runBtn.dataset.action || '运行';
            if (stopBtn) stopBtn.hidden = true;
            const silent = replaying;
            replaying = false;
            if (status === 'done') {
                setStatus('done', '已完成');
                if (bar) bar.style.width = '100%';
                if (!silent) toast('运行完成', 'ok');
            } else if (status === 'cancelled') {
                setStatus('idle', '已停止');
                if (!silent) toast('已停止运行', 'info');
            } else {
                setStatus('error', '出错');
                if (!silent) toast(message || '运行出错', 'warn');
            }
        }

        function handleEvent(ev) {
            if (ev.type === 'log') {
                appendLog(ev.text, ev.level, ev.time);
            } else if (ev.type === 'progress') {
                if (progress) progress.hidden = false;
                if (bar) bar.style.width = Math.max(0, Math.min(100, ev.value)) + '%';
            } else if (ev.type === 'result') {
                showResult(ev.title, ev.lines, ev.html);
            } else if (ev.type === 'live-init') {
                initLivePanel(ev.title, ev.text);
            } else if (ev.type === 'item') {
                handleLiveItem(ev);
            } else if (ev.type === 'status') {
                finishJob(ev.status, ev.message);
            }
        }

        function connectStream(jobId) {
            closeStream();
            const es = new EventSource(`/api/tools/jobs/${jobId}/stream`);
            eventSource = es;
            es.onmessage = (event) => {
                let ev;
                try { ev = JSON.parse(event.data); } catch { return; }
                handleEvent(ev);
            };
            es.onerror = () => {
                if (eventSource !== es) return;
                closeStream();
                if (!running || !currentJobId) return;
                setTimeout(async () => {
                    if (!running || !currentJobId) return;
                    try {
                        const resp = await fetch(`/api/tools/jobs/${currentJobId}`);
                        if (!resp.ok) return;
                        const snap = await resp.json();
                        (snap.logs || []).forEach((l) => {
                            if (!logLines.some((x) => x.endsWith(l.text))) appendLog(l.text, l.level, l.time);
                        });
                        if (Array.isArray(snap.events) && snap.events.length) {
                            if (liveFeed) liveFeed.innerHTML = '';
                            snap.events.forEach((item) => {
                                if (item.type === 'live-init') initLivePanel(item.title, item.text);
                                else handleLiveItem(item);
                            });
                        }
                        if (snap.result) showResult(snap.result.title, snap.result.lines, snap.result.html);
                        if (snap.status !== 'running') finishJob(snap.status, snap.error);
                        else connectStream(currentJobId);
                    } catch { /* ignore reconnect errors */ }
                }, 1200);
            };
        }

        function applyRunningState() {
            running = true;
            if (emptyEl) emptyEl.hidden = true;
            runBtn.disabled = true;
            runBtn.classList.add('is-running');
            if (runLabel) runLabel.textContent = '正在运行…';
            if (stopBtn) stopBtn.hidden = false;
            setStatus('running', '运行中');
            if (progress) progress.hidden = false;
        }

        async function restoreLatestJob() {
            if (!implemented || !toolId) return;
            try {
                const resp = await fetch('/api/tools/' + encodeURIComponent(toolId) + '/job');
                if (!resp.ok) return;
                const data = await resp.json();
                if (!data.jobId) return;
                if (data.status !== 'running' && livePanel && livePanel.dataset.history === 'recall') return;
                if (emptyEl) emptyEl.hidden = true;
                if (data.status === 'running') {
                    applyRunningState();
                    if (bar) bar.style.width = Math.max(4, Math.min(100, Number(data.progress) || 4)) + '%';
                    currentJobId = data.jobId;
                    connectStream(data.jobId);
                } else {
                    replaying = true;
                    currentJobId = data.jobId;
                    connectStream(data.jobId);
                }
            } catch { /* ignore restore errors */ }
        }

        function confirmDangerousRun() {
            const value = (name) => fieldValue(name);
            if (toolId === 'dup-file' && value('action') === 'recycle') {
                return window.confirm('确定把重复文件移入回收站吗？\n\n· 每组只保留一份（优先保留不在 cache / temp 目录且创建时间最早的文件）\n· 如果扫描的是微信数据目录，被微信引用的重复文件移走后可能导致聊天里的图片 / 视频无法显示\n· 不确定时请先选择「仅列出结果」确认');
            }
            if (toolId === 'file-organizer' && value('preview') === 'false') {
                return window.confirm('确定执行文件整理吗？\n\n· 将按所选规则把文件移动到新的文件夹\n· 文件移动后不易还原，建议先用「预览」确认整理方案\n· 如果整理的是微信文件目录，移动后聊天里的旧文件路径可能失效');
            }
            if (toolId === 'dat-video' && value('keep') === 'false') {
                return window.confirm('确定删除原始 .mp4.dat 文件吗？\n\n· 解密成功后原始 .dat 文件会被永久删除（不进回收站）\n· 建议保留原始文件，确认视频可以正常播放后再手动清理');
            }
            if (toolId === 'cache-clean') {
                return window.confirm('确定清理微信缓存/日志吗？\n\n· 将永久删除所选范围内的微信缓存、日志或更新安装包（不进回收站）\n· 不会删除聊天记录、聊天文件与数据库\n· 微信正在运行时部分文件可能被占用而跳过');
            }
            if (toolId === 'data-migrate') {
                const keep = value('keep') === 'true';
                return window.confirm(keep
                    ? '确定开始复制数据吗？\n\n· 将把原数据目录完整复制到目标目录，并保留原目录（不创建目录链接）'
                    : '确定迁移微信数据目录吗？\n\n· 将把原数据目录完整复制到目标目录\n· 原目录会被替换为指向新位置的目录链接，完成后请重新打开微信确认正常\n· 请确认已完全退出微信，目标磁盘空间充足');
            }
            if (toolId === 'process-manager') {
                const action = value('action');
                const label = action === 'kill-extra' ? '结束多开实例' : action === 'kill-all' ? '结束全部微信进程' : '重启微信';
                return window.confirm(`确定${label}吗？\n\n· 微信会被关闭${action === 'restart' ? '并重新启动' : ''}\n· 请确认没有正在发送的文件或消息`);
            }
            if (toolId === 'account-switch') {
                return window.confirm(value('mode') === 'logout'
                    ? '确定退出当前账号并关闭微信吗？'
                    : '确定重启微信并切换到登录界面吗？\n\n· 当前微信会被关闭并重新启动\n· 需要在登录界面手动确认要登录的账号');
            }
            if (toolId === 'chat-restore') {
                return window.confirm('确定还原备份吗？\n\n· 会把备份文件写入还原目标目录并覆盖同名文件\n· 请确保微信已完全退出，否则数据库被占用会还原失败\n· 请确认选择的备份来源与目标账号一致');
            }
            return true;
        }

        async function runReal() {
            if (running) return;
            if (!confirmDangerousRun()) return;
            resetOutput();
            applyRunningState();
            if (bar) bar.style.width = '4%';
            if (store.get('recallNotify', true) !== false && 'Notification' in window && Notification.permission === 'default') {
                try { Notification.requestPermission().catch(() => {}); } catch { /* ignore */ }
            }

            try {
                const resp = await fetch(`/api/tools/${encodeURIComponent(toolId)}/run`, {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify(collectFields()),
                });
                const data = await resp.json().catch(() => ({}));
                if (!resp.ok) {
                    finishJob('error', data.error || '启动失败');
                    return;
                }
                currentJobId = data.jobId;
                connectStream(currentJobId);
            } catch {
                finishJob('error', '无法连接到本机服务，请确认应用正在运行');
            }
        }

        async function stopReal() {
            if (!currentJobId) return;
            if (stopBtn) stopBtn.disabled = true;
            try {
                await fetch(`/api/tools/jobs/${currentJobId}/cancel`, { method: 'POST' });
                toast('正在停止…', 'info');
            } catch {
                toast('停止失败', 'warn');
            } finally {
                if (stopBtn) stopBtn.disabled = false;
            }
        }

        async function loadConversations() {
            const pickers = $$('[data-conversation-picker]');
            if (!pickers.length) return;
            pickers.forEach((picker) => { picker.disabled = true; });
            try {
                const resp = await fetch('/api/chat/conversations');
                const data = await resp.json();
                pickers.forEach((picker) => {
                    const current = picker.value;
                    picker.innerHTML = '<option value="">全部会话（不限定）</option>';
                    if (data.ok && Array.isArray(data.conversations)) {
                        data.conversations.forEach((conv) => {
                            const opt = document.createElement('option');
                            opt.value = conv.username;
                            opt.textContent = `${conv.name}${conv.isGroup ? '（群聊）' : ''} · ${conv.count} 条`;
                            picker.appendChild(opt);
                        });
                    } else {
                        const opt = document.createElement('option');
                        opt.value = '';
                        opt.textContent = '无法加载会话列表：' + (data.error || '未知错误');
                        picker.appendChild(opt);
                    }
                    picker.value = current;
                    picker.disabled = false;
                });
            } catch {
                pickers.forEach((picker) => { picker.disabled = false; });
            }
        }

        function fieldValue(name) {
            const els = $$(`[name="${name}"]`, form);
            if (!els.length) return null;
            const first = els[0];
            if (first.type === 'radio') {
                const checked = els.find((el) => el.checked);
                return checked ? checked.value : '';
            }
            if (first.type === 'checkbox') return first.checked ? 'true' : 'false';
            return first.value;
        }

        function showWhenMatches(expr) {
            const [dep, vals] = expr.split('=');
            const current = fieldValue(dep);
            return current === null || (vals || '').split(',').includes(current);
        }

        function syncConditionalFields() {
            if (!form) return;
            $$('[data-show-when]', form).forEach((el) => {
                const active = showWhenMatches(el.dataset.showWhen);
                el.hidden = !active;
                $$('[name]', el).forEach((input) => { input.disabled = !active; });
            });
        }

        form?.addEventListener('change', (event) => {
            const target = event.target;
            if (!(target instanceof HTMLElement)) return;
            if (target.matches('input[name="target"]') && livePanel && livePanel.dataset.history === 'recall' && !running) {
                loadRecallPage(1);
            }
            if (target.matches('[data-conversation-picker]') && target.value) {
                const fieldEl = target.closest('[data-show-when]');
                if (fieldEl) {
                    const [dep, vals] = fieldEl.dataset.showWhen.split('=');
                    const allowed = (vals || '').split(',');
                    if (!allowed.includes(fieldValue(dep))) {
                        const val = allowed[0];
                        const els = $$(`[name="${dep}"]`, form);
                        const radio = els.find((el) => el.type === 'radio' && el.value === val);
                        if (radio) radio.checked = true;
                        else if (els[0]) els[0].value = val;
                    }
                }
            }
            syncConditionalFields();
        });

        runBtn.addEventListener('click', () => {
            if (implemented) runReal();
            else runDemo();
        });
        stopBtn?.addEventListener('click', stopReal);
        livePrev?.addEventListener('click', () => { if (recallPage > 1) loadRecallPage(recallPage - 1); });
        liveNext?.addEventListener('click', () => { loadRecallPage(recallPage + 1); });
        recallSearch?.addEventListener('input', () => {
            if (recallSearchTimer) clearTimeout(recallSearchTimer);
            recallSearchTimer = setTimeout(() => {
                recallSearchTimer = null;
                recallQuery = (recallSearch.value || '').trim();
                loadRecallPage(1);
            }, 260);
        });
        recallClear?.addEventListener('click', async () => {
            if (!window.confirm('清空全部撤回记录？已保存的图片、语音等文件不会被删除。')) return;
            try {
                const resp = await fetch('/api/recall/history/clear', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ target: fieldValue('target') || '' }),
                });
                const data = await resp.json();
                if (data.ok) {
                    toast('已清空撤回记录', 'info');
                    recallPage = 1;
                    loadRecallPage(1);
                } else {
                    toast('清空失败', 'warn');
                }
            } catch { toast('清空失败', 'warn'); }
        });
        document.addEventListener('click', async (event) => {
            if (!(event.target instanceof Element)) return;
            const preview = event.target.closest('.recall-thumb-btn');
            if (preview) {
                openViewer(preview.dataset.kind || 'image', preview.dataset.preview || '', preview.dataset.poster || '');
                return;
            }
            const del = event.target.closest('.recall-del');
            if (!del) return;
            const line = Number(del.dataset.delLine);
            if (!Number.isInteger(line) || line < 0) return;
            if (!window.confirm('删除这条撤回记录？')) return;
            try {
                const resp = await fetch('/api/recall/history/delete', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ target: fieldValue('target') || '', line }),
                });
                const data = await resp.json();
                if (data.ok) {
                    toast('已删除这条记录', 'info');
                    loadRecallPage(recallPage);
                } else {
                    toast('删除失败', 'warn');
                }
            } catch { toast('删除失败', 'warn'); }
        });
        document.addEventListener('click', (event) => {
            const target = event.target instanceof Element ? event.target.closest('.recall-play') : null;
            if (!target) return;
            const src = target.dataset.src;
            if (!src) return;
            if (recallAudio && recallAudioBtn === target) {
                if (recallAudio.paused) recallAudio.play().catch(() => {});
                else recallAudio.pause();
                return;
            }
            if (recallAudio) {
                const oldBtn = recallAudioBtn;
                recallAudio.pause();
                syncRecallAudioBtn(oldBtn, false);
            }
            const audio = new Audio(src);
            recallAudio = audio;
            recallAudioBtn = target;
            audio.addEventListener('play', () => syncRecallAudioBtn(target, true));
            audio.addEventListener('pause', () => syncRecallAudioBtn(target, false));
            audio.addEventListener('ended', () => {
                syncRecallAudioBtn(target, false);
                if (recallAudio === audio) { recallAudio = null; recallAudioBtn = null; }
            });
            audio.play().catch(() => {
                syncRecallAudioBtn(target, false);
                if (recallAudio === audio) { recallAudio = null; recallAudioBtn = null; }
            });
        });

        copyBtn?.addEventListener('click', async () => {
            if (!logLines.length) {
                toast('暂无日志可复制', 'info');
                return;
            }
            try {
                await navigator.clipboard.writeText(logLines.join('\n'));
                toast('已复制运行日志', 'ok');
            } catch {
                toast('复制失败，请手动选择日志文本', 'warn');
            }
        });

        resetFieldsBtn?.addEventListener('click', () => {
            if (!form) return;
            $$('input[data-default]', form).forEach((input) => { input.value = input.dataset.default; });
            $$('select[data-default]', form).forEach((select) => { select.value = select.dataset.default; });
            $$('input[type="radio"][data-default-checked]', form).forEach((input) => {
                input.checked = input.dataset.defaultChecked === 'true';
            });
            $$('input[type="checkbox"][data-default-checked]', form).forEach((input) => {
                input.checked = input.dataset.defaultChecked === 'true';
            });
            if (!running) resetOutput();
            syncConditionalFields();
            toast(running ? '已重置参数（任务运行中，输出保持不变）' : '已重置参数', 'info');
        });

        form?.addEventListener('click', (event) => {
            const stepBtn = event.target.closest('[data-step]');
            if (stepBtn) {
                const input = stepBtn.parentElement?.querySelector('input[type="number"]');
                if (!input) return;
                const min = Number(input.min || 1);
                const max = Number(input.max || 99);
                const next = Math.min(max, Math.max(min, (Number(input.value) || min) + Number(stepBtn.dataset.step)));
                input.value = String(next);
                return;
            }
            const browseBtn = event.target.closest('[data-browse]');
            if (browseBtn) {
                const fieldEl = browseBtn.closest('.field');
                folderPicker.open(fieldEl?.querySelector('input[name]'), browseBtn.dataset.browse === 'file');
            }
        });

        syncConditionalFields();
        loadConversations().then(syncConditionalFields);
        restoreLatestJob();
        if (livePanel && livePanel.dataset.history === 'recall') loadRecallPage(1);
    }

    document.addEventListener('click', async (event) => {
        const btn = event.target.closest('[data-open-path]');
        if (!btn) return;
        const path = btn.dataset.openPath;
        if (!path) return;
        try {
            const resp = await fetch('/api/system/open', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ path }),
            });
            const data = await resp.json().catch(() => ({}));
            if (data.ok) toast('已打开', 'ok');
            else toast(data.error || '打开失败', 'warn');
        } catch {
            toast('打开失败', 'warn');
        }
    });

    // ───────────────────────── 文件夹选择器 ─────────────────────────
    const folderPicker = {
        modal: null,
        input: null,
        pathInput: null,
        list: null,
        upBtn: null,
        currentPath: '',
        parentPath: null,
        mode: 'dir',
        init() {
            this.modal = $('#folderPicker');
            if (!this.modal) return;
            this.pathInput = $('#fpPath', this.modal);
            this.list = $('#fpList', this.modal);
            this.upBtn = $('#fpUp', this.modal);
            this.selectBtn = $('#fpSelect', this.modal);
            this.mkdirBtn = $('#fpMkdir', this.modal);
            this.newName = $('#fpNewName', this.modal);

            this.modal.addEventListener('click', (event) => {
                if (event.target.closest('[data-fp-close]')) { this.close(); return; }
                const fileItem = event.target.closest('[data-fp-file]');
                if (fileItem) { this.pickFile(fileItem.dataset.fpFile); return; }
                const item = event.target.closest('[data-fp-path]');
                if (item) { this.load(item.dataset.fpPath); }
            });
            this.upBtn?.addEventListener('click', () => { if (this.parentPath) this.load(this.parentPath); });
            $('#fpGo', this.modal)?.addEventListener('click', () => this.load(this.pathInput.value.trim()));
            this.pathInput?.addEventListener('keydown', (event) => {
                if (event.key === 'Enter') { event.preventDefault(); this.load(this.pathInput.value.trim()); }
            });
            this.selectBtn?.addEventListener('click', () => this.confirm());
            this.mkdirBtn?.addEventListener('click', async () => {
                const name = (this.newName?.value || '').trim();
                if (!name) { toast('请输入文件夹名称', 'info'); return; }
                if (!this.currentPath) { toast('请先进入一个磁盘或文件夹', 'info'); return; }
                try {
                    const resp = await fetch('/api/fs/mkdir', {
                        method: 'POST',
                        headers: { 'Content-Type': 'application/json' },
                        body: JSON.stringify({ path: this.currentPath, name }),
                    });
                    const data = await resp.json().catch(() => ({}));
                    if (!data.ok) { toast(data.error || '新建失败', 'warn'); return; }
                    this.newName.value = '';
                    toast('已创建文件夹', 'ok');
                    await this.load(data.path);
                } catch {
                    toast('新建失败', 'warn');
                }
            });
            document.addEventListener('keydown', (event) => {
                if (event.key === 'Escape' && !this.modal.hidden) this.close();
            });
        },
        open(input, fileMode = false) {
            if (!this.modal) return;
            this.input = input;
            this.mode = fileMode ? 'file' : 'dir';
            const title = $('#fpTitle', this.modal);
            if (title) title.textContent = this.mode === 'file' ? '选择文件或文件夹' : '选择文件夹';
            this.modal.hidden = false;
            document.body.classList.add('modal-open');
            this.load((input?.value || '').trim());
        },
        pickFile(path) {
            if (!this.input) return;
            this.input.value = path;
            this.input.dispatchEvent(new Event('change', { bubbles: true }));
            this.close();
            toast('已选择文件', 'ok');
        },
        close() {
            if (!this.modal) return;
            this.modal.hidden = true;
            document.body.classList.remove('modal-open');
        },
        confirm() {
            if (!this.input) return;
            if (!this.currentPath) { toast('请先选择一个文件夹', 'info'); return; }
            this.input.value = this.currentPath;
            this.input.dispatchEvent(new Event('change', { bubbles: true }));
            this.close();
            toast('已选择文件夹', 'ok');
        },
        async load(path) {
            this.list.innerHTML = '<div class="fp-empty">正在读取…</div>';
            try {
                const resp = await fetch('/api/fs/list?path=' + encodeURIComponent(path || '') + (this.mode === 'file' ? '&files=1' : ''));
                const data = await resp.json();
                if (!data.ok) {
                    if (path) toast(data.error || '无法打开该目录', 'warn');
                    this.list.innerHTML = `<div class="fp-empty">${esc(data.error || '无法打开该目录')}</div>`;
                    return;
                }
                this.currentPath = data.path || '';
                this.parentPath = data.parent || null;
                this.pathInput.value = this.currentPath;
                if (this.upBtn) this.upBtn.disabled = !this.parentPath;
                const entries = data.entries || [];
                if (!entries.length) {
                    this.list.innerHTML = this.mode === 'file'
                        ? '<div class="fp-empty">这个文件夹里没有文件或子文件夹，可直接点击「选择此文件夹」</div>'
                        : '<div class="fp-empty">这个文件夹里没有子文件夹，可直接点击「选择此文件夹」</div>';
                    return;
                }
                this.list.innerHTML = entries.map((entry) => {
                    const icon = entry.isDir ? 'i-folder' : 'i-file-down';
                    const attr = entry.isDir ? 'data-fp-path="' + esc(entry.path) + '"' : 'data-fp-file="' + esc(entry.path) + '"';
                    return '<button class="fp-item" type="button" role="option" ' + attr + '><svg class="icon"><use href="#' + icon + '"></use></svg><span>' + esc(entry.name) + '</span></button>';
                }).join('');
            } catch {
                this.list.innerHTML = '<div class="fp-empty">读取目录失败</div>';
            }
        }
    };

    // ───────────────────────── 初始化 ─────────────────────────
    folderPicker.init();
    const page = document.body.dataset.page || '';
    const currentToolId = document.body.dataset.toolId;
    if (currentToolId) recordRecent(currentToolId);

    syncFavUI();
    syncRecentCounts();
    renderRecentStrip();

    if (page === 'tools') initCatalog();
    if (page === 'favorites') initFavoritesPage();
    if (page === 'recents') initRecentsPage();
    if (page === 'settings') initSettingsPage();
    if (currentToolId) initWorkbench();
})();
