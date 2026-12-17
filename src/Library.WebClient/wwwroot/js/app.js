const API_BASE = '/api';

const VIEW_META = {
  catalog: { group: 'Cổng Bạn đọc', page: 'Danh mục sách', admin: false },
  lookup: { group: 'Cổng Bạn đọc', page: 'Tra cứu phiếu', admin: false },
  dashboard: { group: 'Quản trị Thủ thư', page: 'Tổng quan hệ thống', admin: true },
  manage: { group: 'Quản trị Thủ thư', page: 'Quản lý phiếu mượn', admin: true },
  members: { group: 'Quản trị Thủ thư', page: 'Quản lý bạn đọc', admin: true },
  queues: { group: 'Quản trị Thủ thư', page: 'Hàng đợi & Outbox', admin: true },
  audit: { group: 'Quản trị Thủ thư', page: 'Nhật ký xử lý', admin: true },
  labs: { group: 'Quản trị Thủ thư', page: 'Kiểm thử kịch bản', admin: true }
};

const ADMIN_VIEWS = new Set(['dashboard', 'manage', 'members', 'queues', 'audit', 'labs']);

const STATUS_LABELS = {
  Pending: 'Pending · Chờ duyệt',
  Reserved: 'Reserved · Đã giữ sách',
  Borrowed: 'Borrowed · Đang mượn',
  Returned: 'Returned · Đã trả',
  Rejected: 'Rejected · Từ chối'
};

const GUID_REGEX = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function loadStoredReaderUser() {
  try {
    const raw = localStorage.getItem('lib_reader_user');
    if (!raw) return null;
    const parsed = JSON.parse(raw);
    if (parsed && typeof parsed === 'object' && parsed.id) {
      return {
        id: String(parsed.id),
        fullName: String(parsed.fullName || ''),
        email: String(parsed.email || ''),
        phoneNumber: String(parsed.phoneNumber || '')
      };
    }
  } catch {
    // Bỏ qua dữ liệu lưu trữ hỏng.
  }
  return null;
}

const state = {
  activeView: 'catalog',
  pendingAdminView: null,
  bookAvailOnly: false,
  userLoanMode: 'all',
  manageStatus: '',
  auditService: '',
  staffToken: localStorage.getItem('lib_staff_token') || '',
  staffName: localStorage.getItem('lib_staff_name') || localStorage.getItem('lib_staff_user') || '',
  readerToken: localStorage.getItem('lib_reader_token') || '',
  readerUser: loadStoredReaderUser(),
  readerLoggingOut: false,
  theme: localStorage.getItem('lib_theme') || 'light',
  sidebarCollapsed: localStorage.getItem('lib_sidebar_collapsed') === '1',
  members: [],
  books: [],
  allBooks: [],
  userLoans: [],
  recentOrders: [],
  bookTimer: null,
  manageTimer: null,
  auditTimer: null,
  pollTimer: null,
  bgPollTimer: null,
  sseRefreshTimer: null,
  highlightTimer: null,
  eventSource: null,
  sseConnected: false,
  refreshPromise: null,
  refreshPending: false,
  telemetryPromise: null,
  topLoaderCount: 0,
  topLoaderHideTimer: null,
  preloaderHidden: false,
  preloaderStartMs: performance.now(),
  cmdOpen: false,
  cmdItems: [],
  cmdIndex: 0,
  loggingOut: false,
  overdueReport: null,
  overdueExpanded: false,
  vlCurlBookId: '',
  vlActiveCap: 'reservations',
  tracker: {
    collapsed: true,
    phase: 'idle',
    id: null,
    bookTitle: '',
    userName: '',
    correlationId: '',
    status: '',
    queued: null,
    replayed: false,
    reasonMessage: '',
    availableCopies: null,
    createdAt: null,
    processedAt: null,
    holdExpiresAtUtc: null,
    errorMessage: '',
    burstNote: '',
    pollTimer: null,
    syncPromise: null
  }
};

function esc(val) {
  if (val === null || val === undefined) return '';
  return String(val)
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#39;');
}

function setText(id, val) {
  const el = document.getElementById(id);
  if (el) el.textContent = val;
}

function formatTime(iso) {
  if (!iso) return '—';
  const d = new Date(iso);
  if (isNaN(d.getTime())) return String(iso);
  return d.toLocaleString('vi-VN', {
    hour: '2-digit',
    minute: '2-digit',
    second: '2-digit',
    day: '2-digit',
    month: '2-digit',
    year: 'numeric'
  });
}

function formatShortDate(iso) {
  if (!iso) return '—';
  const d = new Date(iso);
  if (isNaN(d.getTime())) return String(iso);
  return d.toLocaleString('vi-VN', {
    hour: '2-digit',
    minute: '2-digit',
    day: '2-digit',
    month: '2-digit'
  });
}

function formatUptime(seconds) {
  const s = Math.max(0, Math.floor(Number(seconds) || 0));
  const h = Math.floor(s / 3600);
  const m = Math.floor((s % 3600) / 60);
  const sec = s % 60;
  if (h > 0) return `${h}g ${m}p`;
  if (m > 0) return `${m}p ${sec}s`;
  return `${sec}s`;
}

function formatElapsedMs(startIso, endIso) {
  if (!startIso || !endIso) return '';
  const start = new Date(startIso).getTime();
  const end = new Date(endIso).getTime();
  if (isNaN(start) || isNaN(end) || end < start) return '';
  const diff = end - start;
  if (diff < 1000) return `${Math.max(1, Math.round(diff))} ms`;
  return `${(diff / 1000).toFixed(2)} giây`;
}

function formatDurationHours(hours) {
  const h = Math.max(0, Number(hours) || 0);
  if (h < 1) return `${Math.max(1, Math.round(h * 60))} phút`;
  if (h < 24) return `${h.toFixed(1)} giờ`;
  return `${(h / 24).toFixed(1)} ngày`;
}

function isTypingTarget(target) {
  if (!(target instanceof Element)) return false;
  const tag = target.tagName;
  if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') return true;
  if (target.isContentEditable) return true;
  return Boolean(target.closest('[contenteditable="true"]'));
}

function initials(fullName) {
  if (!fullName) return 'BD';
  const words = fullName.trim().split(/\s+/);
  if (words.length === 1) return words[0].slice(0, 2).toUpperCase();
  return (words[0][0] + words[words.length - 1][0]).toUpperCase();
}

function statusText(status) {
  return STATUS_LABELS[status] || status;
}

function newTokenId(prefix) {
  if (globalThis.crypto && typeof globalThis.crypto.randomUUID === 'function') {
    return `${prefix}-${globalThis.crypto.randomUUID().slice(0, 12)}`;
  }
  return `${prefix}-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 8)}`;
}

function requestHeaders(extra = {}, includeAuth = false) {
  const h = {
    'X-Correlation-ID': newTokenId('web'),
    ...extra
  };
  if (includeAuth && state.staffToken) {
    h['Authorization'] = `Bearer ${state.staffToken}`;
  }
  return h;
}

function authHeaders(extra = {}) {
  return requestHeaders(extra, true);
}

function readerAuthHeaders(extra = {}) {
  const h = requestHeaders(extra, false);
  if (state.readerToken) {
    h['Authorization'] = `Bearer ${state.readerToken}`;
  }
  return h;
}

function activeAuthHeaders(extra = {}) {
  if (state.staffToken) return authHeaders(extra);
  if (state.readerToken) return readerAuthHeaders(extra);
  return requestHeaders(extra, false);
}

function extractErrorMessage(data, fallback) {
  if (!data || typeof data !== 'object') return fallback;
  return data.message || data.detail || data.title || fallback;
}

function isStatusUp(val) {
  if (!val) return false;
  const n = String(val).trim().toLowerCase();
  return n === 'connected' || n === 'healthy' || n === 'ok';
}

function notify(html, isError = false) {
  const box = document.getElementById('toastBox');
  if (!box) return;
  const el = document.createElement('div');
  el.className = 'toast' + (isError ? ' error' : '');
  el.innerHTML = html;
  box.appendChild(el);
  setTimeout(() => {
    el.style.opacity = '0';
    el.style.transition = 'opacity 0.2s';
    setTimeout(() => el.remove(), 220);
  }, 4600);
}

async function copyId(value, label = 'Mã') {
  if (!value) return;
  let copied = false;

  try {
    if (navigator.clipboard && typeof navigator.clipboard.writeText === 'function') {
      await navigator.clipboard.writeText(value);
      copied = true;
    }
  } catch {
    copied = false;
  }

  if (!copied) {
    try {
      const ta = document.createElement('textarea');
      ta.value = value;
      ta.setAttribute('readonly', '');
      ta.style.position = 'fixed';
      ta.style.opacity = '0';
      document.body.appendChild(ta);
      ta.select();
      copied = document.execCommand('copy');
      ta.remove();
    } catch {
      copied = false;
    }
  }

  if (copied) {
    notify(`Đã sao chép ${esc(label)}: <code>${esc(value)}</code>`);
  } else {
    notify(`Không thể sao chép tự động ${esc(label)}: <code>${esc(value)}</code>`, true);
  }
}

function extractFilename(contentDisposition, fallback) {
  if (!contentDisposition) return fallback;
  const utfMatch = /filename\*=UTF-8''([^;]+)/i.exec(contentDisposition);
  if (utfMatch) {
    try { return decodeURIComponent(utfMatch[1].trim()); } catch { /* ignore */ }
  }
  const plainMatch = /filename="?([^";]+)"?/i.exec(contentDisposition);
  return plainMatch ? plainMatch[1].trim() : fallback;
}

const app = {
  startTopLoader() {
    state.topLoaderCount++;
    clearTimeout(state.topLoaderHideTimer);
    const el = document.getElementById('topLoader');
    if (!el) return;
    el.classList.remove('is-done');
    el.classList.add('is-active');
  },

  finishTopLoader() {
    state.topLoaderCount = Math.max(0, state.topLoaderCount - 1);
    if (state.topLoaderCount > 0) return;
    const el = document.getElementById('topLoader');
    if (!el) return;
    el.classList.add('is-done');
    clearTimeout(state.topLoaderHideTimer);
    state.topLoaderHideTimer = setTimeout(() => {
      if (state.topLoaderCount === 0) {
        el.classList.remove('is-active', 'is-done');
      }
    }, 240);
  },

  showPagePreloader(message = 'Đang chuyển trang...') {
    const el = document.getElementById('pagePreloader');
    if (!el) return;
    setText('preloaderText', message);
    el.style.display = '';
    requestAnimationFrame(() => el.classList.remove('is-hidden'));
    state.preloaderHidden = false;
    state.preloaderStartMs = performance.now();
  },

  hidePagePreloader() {
    if (state.preloaderHidden) return;
    state.preloaderHidden = true;
    const el = document.getElementById('pagePreloader');
    const elapsed = performance.now() - state.preloaderStartMs;
    const remaining = Math.max(0, 340 - elapsed);
    setTimeout(() => {
      this.finishTopLoader();
      if (!el) return;
      el.classList.add('is-hidden');
      setTimeout(() => {
        if (state.preloaderHidden) el.style.display = 'none';
      }, 360);
    }, remaining);
  },

  applyTheme() {
    document.documentElement.setAttribute('data-theme', state.theme);
    const icon = document.getElementById('themeIcon');
    if (icon) {
      icon.innerHTML = state.theme === 'dark'
        ? '<circle cx="12" cy="12" r="5"/><line x1="12" y1="1" x2="12" y2="3"/><line x1="12" y1="21" x2="12" y2="23"/><line x1="4.22" y1="4.22" x2="5.64" y2="5.64"/><line x1="18.36" y1="18.36" x2="19.78" y2="19.78"/><line x1="1" y1="12" x2="3" y2="12"/><line x1="21" y1="12" x2="23" y2="12"/><line x1="4.22" y1="19.78" x2="5.64" y2="18.36"/><line x1="18.36" y1="5.64" x2="19.78" y2="4.22"/>'
        : '<path d="M21 12.79A9 9 0 1 1 11.21 3 7 7 0 0 0 21 12.79z"/>';
    }
  },

  toggleTheme() {
    state.theme = state.theme === 'dark' ? 'light' : 'dark';
    localStorage.setItem('lib_theme', state.theme);
    this.applyTheme();
  },

  applySidebar() {
    const shell = document.getElementById('appShell');
    shell?.classList.toggle('sidebar-collapsed', state.sidebarCollapsed);
    const toggleBtn = document.getElementById('sidebarToggleBtn');
    if (toggleBtn) {
      const label = state.sidebarCollapsed ? 'Mở rộng thanh điều hướng' : 'Thu gọn thanh điều hướng';
      toggleBtn.setAttribute('title', label);
      toggleBtn.setAttribute('aria-label', label);
      toggleBtn.setAttribute('aria-expanded', state.sidebarCollapsed ? 'false' : 'true');
    }
  },

  toggleSidebar() {
    state.sidebarCollapsed = !state.sidebarCollapsed;
    localStorage.setItem('lib_sidebar_collapsed', state.sidebarCollapsed ? '1' : '0');
    this.applySidebar();
  },

  isStaff() {
    return Boolean(state.staffToken);
  },

  isReader() {
    return !this.isStaff() && Boolean(state.readerToken && state.readerUser && state.readerUser.id);
  },

  isGuest() {
    return !this.isStaff() && !this.isReader();
  },

  normalizeViewName(raw) {
    const cleaned = String(raw || '').trim().toLowerCase();
    const mapped = cleaned === 'lab' ? 'labs' : cleaned;
    return VIEW_META[mapped] ? mapped : null;
  },

  goToLogin(nextView, { expired = false, mode = null } = {}) {
    const fallbackView = (mode === 'reader' || mode === 'register') ? 'catalog' : 'dashboard';
    const safeNext = this.normalizeViewName(nextView) || fallbackView;
    const resolvedMode = mode || (ADMIN_VIEWS.has(safeNext) ? 'staff' : 'reader');
    const qs = new URLSearchParams({ mode: resolvedMode, next: safeNext });
    if (expired) qs.set('expired', '1');
    const loaderText = resolvedMode === 'register'
      ? 'Đang mở trang đăng ký thẻ Bạn đọc...'
      : (resolvedMode === 'reader' ? 'Đang mở trang đăng nhập Bạn đọc...' : 'Đang mở trang đăng nhập Thủ thư...');
    this.startTopLoader();
    this.showPagePreloader(loaderText);
    this.disconnectSse(false);
    window.location.href = `/login?${qs.toString()}`;
  },

  syncAuthUi() {
    const shell = document.getElementById('appShell');
    shell?.classList.toggle('is-staff', this.isStaff());
    shell?.classList.toggle('is-reader', this.isReader());
    this.renderStaffPill();
    this.renderReaderRoleUi();
  },

  renderReaderRoleUi() {
    if (this.isStaff()) {
      this.syncActiveReaderInfo();
      return;
    }

    if (this.isReader()) {
      const u = state.readerUser;
      const av = initials(u.fullName || u.email);
      const contact = [u.email, u.phoneNumber].filter(Boolean).join(' · ') || 'Thẻ bạn đọc';
      const displayName = u.fullName || u.email || 'Bạn đọc';

      setText('readerSelfAvatar', av);
      setText('sidebarSelfAvatar', av);
      setText('readerSelfNameInline', displayName);
      setText('readerSelfMeta', contact);
      setText('sidebarSelfName', displayName);
      setText('sidebarSelfEmail', u.email || u.phoneNumber || 'Thẻ thư viện');
      setText('readerSubLabel', `${displayName} · ${contact}`);
      setText('readerTopPillText', `Bạn đọc: ${displayName} · Thoát`);

      const selfBox = document.getElementById('sidebarReaderSelfBox');
      if (selfBox) {
        selfBox.title = `Bạn đọc: ${displayName} (${contact})`;
      }
      return;
    }

    // Chế độ Khách (Zero PII)
    setText('readerSubLabel', 'Đăng nhập Bạn đọc để theo dõi sách đã đặt & đang mượn của riêng bạn.');
    setText('userLoanCountBadge', '0');
    setText('readerSelfLoanCount', '0');
    setText('catalogReaderLoanCount', '0');
  },

  switchView(view) {
    const resolved = view === 'home' ? (this.isStaff() ? 'dashboard' : 'catalog') : view;
    if (!VIEW_META[resolved]) return;

    try {
      window.scrollTo({ top: 0, left: 0, behavior: 'instant' });
    } catch {
      window.scrollTo(0, 0);
    }
    document.documentElement.scrollTop = 0;
    document.body.scrollTop = 0;
    const mainWrap = document.querySelector('.main-wrap');
    if (mainWrap) mainWrap.scrollTop = 0;

    document.querySelectorAll('.view-pane').forEach(p => p.classList.remove('active'));
    document.querySelectorAll('.nav-item').forEach(b => b.classList.remove('active'));
    document.getElementById(`nav-${resolved}`)?.classList.add('active');
    setText('bcGroup', VIEW_META[resolved].group);
    setText('bcPage', VIEW_META[resolved].page);
    document.getElementById('appShell')?.classList.remove('mobile-nav-open');

    if (ADMIN_VIEWS.has(resolved) && !this.isStaff()) {
      state.pendingAdminView = resolved;
      state.activeView = 'auth-gate';
      setText('authGateTarget', `Bạn đang mở: ${VIEW_META[resolved].page}`);
      const loginLink = document.getElementById('authGateLoginLink');
      if (loginLink) loginLink.setAttribute('href', `/login?mode=staff&next=${encodeURIComponent(resolved)}`);
      document.getElementById('pane-auth-gate')?.classList.add('active');
      return;
    }

    state.pendingAdminView = null;
    state.activeView = resolved;
    document.getElementById(`pane-${resolved}`)?.classList.add('active');

    const loadTasks = [];
    if (resolved === 'dashboard') loadTasks.push(this.loadDashboard());
    if (resolved === 'catalog') loadTasks.push(this.loadBooks(), this.loadUserLoans());
    if (resolved === 'manage') loadTasks.push(this.loadAllOrders(), this.loadOverdueAlerts());
    if (resolved === 'members') {
      if (state.members.length === 0 && this.isStaff()) loadTasks.push(this.loadMembers());
      else this.renderMembers();
    }
    if (resolved === 'queues') loadTasks.push(this.loadTelemetry(), this.loadPrometheusMetrics());
    if (resolved === 'audit') loadTasks.push(this.loadAuditLogs());
    if (resolved === 'lookup') this.ensureLookupRecentChips();

    if (loadTasks.length > 0) {
      this.startTopLoader();
      Promise.allSettled(loadTasks).finally(() => this.finishTopLoader());
    }
  },

  hasOpenOverlay() {
    return state.cmdOpen || Boolean(document.querySelector('.sheet.open'));
  },

  focusActiveSearchInput() {
    const map = {
      catalog: 'bookSearch',
      manage: 'manageSearch',
      audit: 'auditSearch',
      lookup: 'lookupInput'
    };
    const inputId = map[state.activeView];
    if (!inputId) return false;
    const input = document.getElementById(inputId);
    if (!(input instanceof HTMLInputElement)) return false;
    input.focus();
    input.select();
    return true;
  },

  openSheet(id) {
    this.closeCommandPalette();
    document.getElementById('overlay')?.classList.add('open');
    document.getElementById(id)?.classList.add('open');
  },

  closeSheets() {
    document.getElementById('overlay')?.classList.remove('open');
    document.querySelectorAll('.sheet').forEach(s => s.classList.remove('open'));
    this.closeCommandPalette();
  },

  setSseBadge(cls, label) {
    const badge = document.getElementById('sseBadge');
    const text = document.getElementById('sseBadgeText');
    if (!badge || !text) return;
    badge.className = `status-pill ${cls}`;
    text.textContent = label;
  },

  disconnectSse(paused = false) {
    clearTimeout(state.sseRefreshTimer);
    clearTimeout(state.bgPollTimer);
    if (state.eventSource) {
      try { state.eventSource.close(); } catch { /* ignore */ }
      state.eventSource = null;
    }
    state.sseConnected = false;
    if (paused) {
      this.setSseBadge('warn', 'Tạm dừng SSE');
    }
  },

  scheduleBackgroundRefresh() {
    clearTimeout(state.bgPollTimer);
    if (document.hidden) return;
    const intervalMs = state.sseConnected ? 15000 : 6000;
    state.bgPollTimer = setTimeout(async () => {
      if (document.hidden) return;
      await this.refreshActiveViews();
      this.scheduleBackgroundRefresh();
    }, intervalMs);
  },

  connectSse() {
    if (typeof EventSource === 'undefined' || document.hidden) return;
    this.disconnectSse(false);

    this.setSseBadge('warn', 'Nối SSE...');
    const es = new EventSource(`${API_BASE}/events/stream`);
    state.eventSource = es;

    const markLive = () => {
      const changed = !state.sseConnected;
      state.sseConnected = true;
      this.setSseBadge('live', 'SSE trực tiếp');
      if (changed) this.scheduleBackgroundRefresh();
    };
    es.onopen = markLive;
    es.addEventListener('connected', markLive);

    const onEvent = () => {
      markLive();
      clearTimeout(state.sseRefreshTimer);
      state.sseRefreshTimer = setTimeout(() => {
        if (!document.hidden) this.refreshActiveViews();
      }, 400);
    };

    es.addEventListener('library-update', onEvent);
    es.onmessage = onEvent;

    es.onerror = () => {
      if (document.hidden) return;
      state.sseConnected = false;
      this.setSseBadge('warn', 'Nối lại SSE...');
      this.scheduleBackgroundRefresh();
    };

    this.scheduleBackgroundRefresh();
  },

  clearStaffSession() {
    state.staffToken = '';
    state.staffName = '';
    state.pendingAdminView = null;
    state.overdueReport = null;
    state.overdueExpanded = false;
    state.members = [];
    localStorage.removeItem('lib_staff_token');
    localStorage.removeItem('lib_staff_name');
    localStorage.removeItem('lib_staff_user');
    const sideSel = document.getElementById('readerSelect');
    const catSel = document.getElementById('catalogReaderSelect');
    if (sideSel) sideSel.innerHTML = '';
    if (catSel) catSel.innerHTML = '';
    state.userLoans = this.isReader() ? state.userLoans : [];
    state.recentOrders = this.isReader() ? [...state.userLoans].slice(0, 6) : [];
    const overdueBanner = document.getElementById('overdueAlertBanner');
    if (overdueBanner) overdueBanner.style.display = 'none';
    const manageBody = document.getElementById('manageTableBody');
    if (manageBody) manageBody.innerHTML = '<tr><td colspan="7" class="empty-box">Vui lòng đăng nhập Thủ thư để xem danh sách phiếu.</td></tr>';
    const auditBody = document.getElementById('auditTableBody');
    if (auditBody) auditBody.innerHTML = '<tr><td colspan="5" class="empty-box">Vui lòng đăng nhập Thủ thư để xem nhật ký xử lý.</td></tr>';
    const recentBox = document.getElementById('recentActivityList');
    if (recentBox) recentBox.innerHTML = '<div class="empty-box">Vui lòng đăng nhập Thủ thư để xem hoạt động hệ thống.</div>';
    this.syncAuthUi();
    this.renderMembers();
    this.renderVlCurlShowcase();
    this.renderLookupRecentChips();
  },

  clearReaderSession() {
    state.readerToken = '';
    state.readerUser = null;
    if (!this.isStaff()) {
      state.userLoans = [];
      state.recentOrders = [];
    }
    localStorage.removeItem('lib_reader_token');
    localStorage.removeItem('lib_reader_user');
    this.syncAuthUi();
    this.renderVlCurlShowcase();
    this.renderLookupRecentChips();
  },

  renderStaffPill() {
    const btn = document.getElementById('staffBtn');
    if (!btn) return;
    if (state.staffToken) {
      btn.classList.add('logged-in');
      btn.textContent = `Thủ thư: ${state.staffName || 'Đã xác thực'} · Thoát`;
      btn.title = 'Nhấn để đăng xuất phiên Thủ thư';
    } else {
      btn.classList.remove('logged-in');
      btn.textContent = 'Đăng nhập thủ thư';
      btn.title = 'Mở trang đăng nhập quyền Thủ thư (/login?mode=staff)';
    }
  },

  handleHttpRejection(res, data) {
    if (res.status === 401) {
      if (this.isStaff() || ADMIN_VIEWS.has(state.activeView)) {
        const wasStaff = Boolean(state.staffToken);
        const returnView = state.pendingAdminView || this.normalizeViewName(state.activeView) || 'dashboard';
        this.clearStaffSession();
        this.goToLogin(returnView, { expired: wasStaff, mode: 'staff' });
        return true;
      }
      if (this.isReader()) {
        this.clearReaderSession();
        this.goToLogin('catalog', { expired: true, mode: 'reader' });
        return true;
      }
      return false;
    }

    if (res.status === 429) {
      const retryAfter = res.headers.get('Retry-After');
      const retryText = retryAfter ? ` Vui lòng thử lại sau ${retryAfter} giây.` : '';
      notify(esc(extractErrorMessage(data, 'Vượt quá giới hạn tần suất yêu cầu (HTTP 429).') + retryText), true);
      return true;
    }

    return false;
  },

  async validateStoredSession() {
    if (!state.staffToken) {
      this.syncAuthUi();
      return 'anonymous';
    }

    let result = 'offline';
    try {
      const res = await fetch(`${API_BASE}/auth/me`, { headers: authHeaders() });
      if (res.ok) {
        const data = await res.json().catch(() => ({}));
        if (data.username) {
          state.staffName = data.username;
          localStorage.setItem('lib_staff_name', data.username);
          localStorage.setItem('lib_staff_user', data.username);
        }
        result = 'valid';
      } else if (res.status === 401) {
        this.clearStaffSession();
        result = 'expired';
      }
    } catch {
      // Giữ trạng thái giao diện khi API tạm gián đoạn.
    } finally {
      this.syncAuthUi();
    }
    return result;
  },

  async validateReaderSession() {
    if (this.isStaff()) {
      return 'skipped';
    }
    if (!state.readerToken) {
      if (state.readerUser) this.clearReaderSession();
      else this.syncAuthUi();
      return 'anonymous';
    }

    let result = 'offline';
    try {
      const res = await fetch(`${API_BASE}/auth/reader/me`, { headers: readerAuthHeaders() });
      if (res.ok) {
        const data = await res.json().catch(() => ({}));
        if (data.user && data.user.id) {
          state.readerUser = {
            id: String(data.user.id),
            fullName: String(data.user.fullName || ''),
            email: String(data.user.email || ''),
            phoneNumber: String(data.user.phoneNumber || '')
          };
          localStorage.setItem('lib_reader_user', JSON.stringify(state.readerUser));
          result = 'valid';
        } else {
          this.clearReaderSession();
          result = 'expired';
        }
      } else if (res.status === 401) {
        this.clearReaderSession();
        result = 'expired';
      }
    } catch {
      // Giữ trạng thái giao diện khi API tạm gián đoạn.
    } finally {
      this.syncAuthUi();
    }
    return result;
  },

  async handleReaderLogout() {
    if (!state.readerToken || state.readerLoggingOut) return;
    state.readerLoggingOut = true;
    let revokedOnServer = false;
    try {
      const res = await fetch(`${API_BASE}/auth/reader/logout`, {
        method: 'POST',
        headers: readerAuthHeaders()
      });
      if (res.ok) {
        revokedOnServer = true;
      }
    } catch {
      // Bỏ qua lỗi mạng khi máy chủ tạm gián đoạn; vẫn xóa phiên cục bộ.
    } finally {
      state.readerLoggingOut = false;
    }

    this.clearReaderSession();
    this.closeSheets();
    await this.loadUserLoans();
    notify(revokedOnServer
      ? 'Đã đăng xuất &amp; thu hồi phiên Bạn đọc — chuyển về <strong>Chế độ Khách</strong>.'
      : 'Đã đăng xuất Bạn đọc — chuyển về <strong>Chế độ Khách</strong>.');
  },

  async handleStaffClick() {
    if (state.staffToken) {
      if (state.loggingOut) return;
      state.loggingOut = true;
      let revokedOnServer = false;
      try {
        const res = await fetch(`${API_BASE}/auth/logout`, {
          method: 'POST',
          headers: authHeaders()
        });
        if (res.ok) {
          revokedOnServer = true;
        }
      } catch {
        // Bỏ qua lỗi mạng hoặc 401 khi máy chủ tạm gián đoạn; vẫn xóa phiên cục bộ.
      } finally {
        state.loggingOut = false;
      }

      this.clearStaffSession();
      this.closeSheets();
      this.switchView('catalog');
      await this.loadUserLoans();
      notify(revokedOnServer
        ? 'Đã đăng xuất &amp; thu hồi phiên Thủ thư — chuyển về <strong>Cổng Bạn đọc</strong>.'
        : 'Đã đăng xuất — chuyển về <strong>Cổng Bạn đọc</strong>.');
    } else {
      this.goToLogin(state.pendingAdminView || 'dashboard', { mode: 'staff' });
    }
  },

  applyTelemetryData(h, stats, q, m, respMs) {
    const pillDb = document.getElementById('pillDb');
    const pillMq = document.getElementById('pillMq');
    const pillLat = document.getElementById('pillLatency');

    if (respMs && pillLat) {
      pillLat.textContent = `API ${Number(respMs).toFixed(1)} ms`;
    }

    if (h) {
      const dbUp = isStatusUp(h.database);
      const mqUp = isStatusUp(h.rabbitmq ?? h.rabbitMq);
      const dbProvider = h.databaseProvider ? `${h.databaseProvider}` : 'PostgreSQL 16';

      if (pillDb) {
        pillDb.className = `status-pill health-hide-sm ${dbUp ? 'live' : 'err'}`;
        pillDb.innerHTML = `<span class="pulse-dot"></span>${esc(dbProvider)}`;
      }
      if (pillMq) {
        pillMq.className = `status-pill health-hide-sm ${mqUp ? 'live' : 'warn'}`;
        pillMq.innerHTML = `<span class="pulse-dot"></span>${mqUp ? 'RabbitMQ' : 'RabbitMQ: Dự phòng'}`;
      }

      setText('svgDbProvider', dbProvider);
      document.getElementById('svgDbRect')?.setAttribute('stroke', dbUp ? '#10b981' : '#ef4444');
      document.getElementById('svgMqRect')?.setAttribute('stroke', mqUp ? '#f59e0b' : '#dc2626');
      document.getElementById('svgApiRect')?.setAttribute('stroke', '#10b981');
    } else {
      if (pillDb) {
        pillDb.className = 'status-pill health-hide-sm err';
        pillDb.innerHTML = '<span class="pulse-dot"></span>API: Mất kết nối';
      }
      if (pillMq) {
        pillMq.className = 'status-pill health-hide-sm err';
        pillMq.innerHTML = '<span class="pulse-dot"></span>RabbitMQ: —';
      }
      document.getElementById('svgApiRect')?.setAttribute('stroke', '#ef4444');
    }

    if (stats) {
      const avail = stats.availableCopies ?? 0;
      const total = stats.totalCopies ?? 0;
      const utilPct = stats.inventoryUtilizationPercent !== undefined
        ? Number(stats.inventoryUtilizationPercent)
        : (total > 0 ? ((total - avail) * 100 / total) : 0);
      const approvalPct = stats.approvalRatePercent !== undefined
        ? Number(stats.approvalRatePercent)
        : 0;
      const overdue = stats.overdueLoans ?? 0;

      setText('kpiBooks', `${avail} / ${total}`);
      setText('vlStatCopies', `${avail}/${total}`);
      setText('kpiBooksSub', `${stats.totalBooks ?? 0} đầu sách · ${stats.totalUsers ?? 0} bạn đọc`);
      setText('kpiUtilPct', `${utilPct.toFixed(1)}% đang mượn/giữ`);
      const utilBar = document.getElementById('kpiUtilBar');
      if (utilBar) utilBar.style.width = `${Math.min(100, Math.max(0, utilPct))}%`;

      setText('kpiOrders', `${stats.totalReservations ?? 0}`);
      setText('kpiApprovalPct', `Tỷ lệ duyệt: ${approvalPct.toFixed(1)}%`);
      const appBar = document.getElementById('kpiApprovalBar');
      if (appBar) appBar.style.width = `${Math.min(100, Math.max(0, approvalPct))}%`;
      const overdueEl = document.getElementById('kpiOverdue');
      if (overdueEl) {
        overdueEl.textContent = `Quá hạn trả: ${overdue}`;
        overdueEl.style.color = overdue > 0 ? 'var(--rose-text)' : '';
      }

      setText('badgeBooks', `${stats.totalBooks ?? 0}`);
      setText('badgeOrders', `${stats.totalReservations ?? 0}`);
      setText('badgeMembers', `${stats.totalUsers ?? 0}`);

      this.renderStatusDistribution(stats);
    }

    if (q) {
      const mainName = q.mainQueueName || 'library.reservations.queue';
      const dlqName = q.deadLetterQueueName || 'library.reservations.dlq';
      const maxRetry = q.maxRetryCount ?? 3;
      const outbox = q.outbox || {
        pending: stats?.outboxPending ?? 0,
        failed: stats?.outboxFailed ?? 0,
        processedLast24h: 0
      };

      setText('qMainQueueName', mainName);
      setText('qDlqQueueName', dlqName);
      setText('qRowMainName', mainName);
      setText('qRowDlqName', dlqName);
      setText('qRowDlqPolicy', `Cô lập sau tối đa ${maxRetry} lần retry`);
      setText('labDlqName', dlqName);
      setText('qDlqSub', `Cô lập gói tin lỗi / vượt ${maxRetry} lần retry`);

      setText('qOutboxPending', `${outbox.pending ?? 0} chờ`);
      setText('qOutboxSub', `Đã gửi 24h: ${outbox.processedLast24h ?? 0} · Lỗi: ${outbox.failed ?? 0}`);
      setText('svgOutboxText', `Outbox: ${outbox.pending ?? 0} chờ · ${outbox.failed ?? 0} lỗi`);
      setText('qRowOutboxDetail', `${outbox.pending ?? 0} chờ · ${outbox.processedLast24h ?? 0} đã gửi (24h) · ${outbox.failed ?? 0} lỗi`);

      const rowMainStatus = document.getElementById('qRowMainStatus');
      const rowDlqStatus = document.getElementById('qRowDlqStatus');
      const rowOutboxStatus = document.getElementById('qRowOutboxStatus');
      if (rowOutboxStatus) {
        const outFailed = (outbox.failed ?? 0) > 0;
        const outPending = (outbox.pending ?? 0) > 0;
        rowOutboxStatus.className = `badge ${outFailed ? 'badge-Rejected' : (outPending ? 'badge-Pending' : 'badge-Borrowed')}`;
        rowOutboxStatus.textContent = outFailed ? `Có ${outbox.failed} lỗi` : (outPending ? `${outbox.pending} chờ gửi` : 'Đồng bộ');
      }

      const dlqCount = q.deadLetterMessages ?? 0;
      const badgeDlq = document.getElementById('badgeDlq');
      const dlqCountEl = document.getElementById('qDlqCount');
      if (q.connected === false) {
        if (badgeDlq) {
          badgeDlq.textContent = '!';
          badgeDlq.classList.add('alert');
        }
        setText('qMainCount', 'Ngắt kết nối');
        setText('qConsumerCount', 'Worker đang quét bù trực tiếp qua CSDL');
        setText('qDlqCount', '—');
        if (dlqCountEl) dlqCountEl.style.color = '';
        setText('svgMqMain', 'Broker: Tạm ngắt');
        setText('svgMqDlq', 'Chế độ quét bù CSDL');
        setText('svgWorkerConsumers', 'Quét trực tiếp CSDL');
        if (rowMainStatus) { rowMainStatus.className = 'badge badge-Pending'; rowMainStatus.textContent = 'Dự phòng CSDL'; }
        setText('qRowMainDetail', 'Broker tạm ngắt · Worker quét bù CSDL');
        if (rowDlqStatus) { rowDlqStatus.className = 'badge badge-Returned'; rowDlqStatus.textContent = 'Không khả dụng'; }
        setText('qRowDlqDetail', 'Chờ RabbitMQ kết nối lại');
      } else {
        if (badgeDlq) {
          badgeDlq.textContent = `${dlqCount}`;
          badgeDlq.classList.toggle('alert', dlqCount > 0);
        }
        setText('qMainCount', `${q.mainQueueMessages ?? 0}`);
        setText('qConsumerCount', `Worker consumers: ${q.mainQueueConsumers ?? 0}`);
        setText('qDlqCount', `${dlqCount}`);
        if (dlqCountEl) dlqCountEl.style.color = dlqCount > 0 ? 'var(--rose-text)' : '';
        setText('svgMqMain', `Hàng đợi: ${q.mainQueueMessages ?? 0} chờ`);
        setText('svgMqDlq', `DLQ: ${dlqCount} · Confirms`);
        setText('svgDlqCount', `DLQ: ${dlqCount} gói tin`);
        setText('svgWorkerConsumers', `Consumers: ${q.mainQueueConsumers ?? 0}`);
        if (rowMainStatus) { rowMainStatus.className = 'badge badge-Borrowed'; rowMainStatus.textContent = 'Đang hoạt động'; }
        setText('qRowMainDetail', `${q.mainQueueMessages ?? 0} bản tin chờ · ${q.mainQueueConsumers ?? 0} consumers`);
        if (rowDlqStatus) {
          rowDlqStatus.className = `badge ${dlqCount > 0 ? 'badge-Rejected' : 'badge-Returned'}`;
          rowDlqStatus.textContent = dlqCount > 0 ? `Có ${dlqCount} gói tin` : 'Trống (0)';
        }
        setText('qRowDlqDetail', `${dlqCount} gói tin chờ phục hồi`);
      }

      const totalBacklog = (outbox.pending ?? 0) + (q.mainQueueMessages ?? 0);
      setText('kpiBacklog', `${totalBacklog}`);
      const backlogBar = document.getElementById('kpiBacklogBar');
      if (backlogBar) backlogBar.style.width = `${Math.min(100, totalBacklog * 10)}%`;
      setText('kpiOutboxMeta', `Outbox: ${outbox.pending ?? 0} chờ · ${outbox.failed ?? 0} lỗi`);
      setText('kpiDlqMeta', `DLQ: ${q.connected === false ? '—' : dlqCount}`);
    }

    if (m) {
      const avg = Number(m.averageLatencyMs ?? 0);
      const p95 = Number(m.p95LatencyMs ?? 0);

      setText('kpiLatency', `${avg.toFixed(1)} ms`);
      setText('vlStatLatency', avg > 0 ? `${avg.toFixed(0)}ms` : '<50ms');
      const latBar = document.getElementById('kpiLatencyBar');
      if (latBar) {
        const latScore = Math.min(100, Math.max(12, Math.round(100 - Math.min(avg, 500) * 0.16)));
        latBar.style.width = `${latScore}%`;
      }
      setText('kpiP95', `Độ trễ P95: ${p95.toFixed(1)} ms`);
      setText('kpiReqs', `${m.totalRequests ?? 0} req · ${m.idempotencyReplays ?? 0} chặn trùng`);

      if (pillLat) pillLat.textContent = `API ${avg.toFixed(1)} ms`;
      setText('archUptime', `Thời gian chạy: ${formatUptime(m.uptimeSeconds)}`);
      setText('svgApiLatency', `TB: ${avg.toFixed(1)}ms · P95: ${p95.toFixed(1)}ms`);
      setText('svgApiReqs', `${m.totalRequests ?? 0} req · ${m.errorRequests ?? 0} lỗi`);
      setText('svgSseText', `SSE: ${m.activeSseConnections ?? 0} kết nối`);

      setText('qPubOk', `${m.rabbitmqPublishSucceeded ?? 0}`);
      setText('qPubSub', `Lỗi gửi: ${m.rabbitmqPublishFailed ?? 0} · Chặn trùng: ${m.idempotencyReplays ?? 0}`);
    }
  },

  async loadTelemetry() {
    if (state.telemetryPromise) return state.telemetryPromise;

    state.telemetryPromise = (async () => {
      try {
        // Ưu tiên 1 roundtrip duy nhất qua /api/dashboard/snapshot để giảm 75% số kết nối trình duyệt.
        const snapRes = await fetch(`${API_BASE}/dashboard/snapshot`, { headers: requestHeaders() });
        if (snapRes.ok) {
          const snap = await snapRes.json().catch(() => null);
          if (snap) {
            this.applyTelemetryData(
              snap.health || null,
              snap.stats || null,
              snap.queues || null,
              snap.metrics || null,
              snapRes.headers.get('X-Response-Time-Ms')
            );
            return;
          }
        }

        // Dự phòng gọi 4 endpoint rời nếu API bản cũ chưa có /dashboard/snapshot.
        if (snapRes.status === 404) {
          const [healthRes, statsRes, qRes, metricsRes] = await Promise.all([
            fetch(`${API_BASE}/health`, { headers: requestHeaders() }),
            fetch(`${API_BASE}/stats`, { headers: requestHeaders() }),
            fetch(`${API_BASE}/queues`, { headers: requestHeaders() }),
            fetch(`${API_BASE}/metrics/summary`, { headers: requestHeaders() })
          ]);
          const h = (healthRes.status === 200 || healthRes.status === 503) ? await healthRes.json().catch(() => null) : null;
          const stats = statsRes.ok ? await statsRes.json().catch(() => null) : null;
          const q = qRes.ok ? await qRes.json().catch(() => null) : null;
          const m = metricsRes.ok ? await metricsRes.json().catch(() => null) : null;
          this.applyTelemetryData(h, stats, q, m, healthRes.headers.get('X-Response-Time-Ms'));
          return;
        }

        this.applyTelemetryData(null, null, null, null, null);
      } catch {
        this.applyTelemetryData(null, null, null, null, null);
      } finally {
        state.telemetryPromise = null;
      }
    })();

    return state.telemetryPromise;
  },

  renderStatusDistribution(stats) {
    const items = [
      { key: 'Pending', label: 'Pending', count: stats.pendingReservations ?? 0, color: '#d97706' },
      { key: 'Reserved', label: 'Reserved', count: stats.reservedReservations ?? 0, color: '#2563eb' },
      { key: 'Borrowed', label: 'Borrowed', count: stats.borrowedReservations ?? 0, color: '#059669' },
      { key: 'Returned', label: 'Returned', count: stats.returnedReservations ?? 0, color: '#64748b' },
      { key: 'Rejected', label: 'Rejected', count: stats.rejectedReservations ?? 0, color: '#dc2626' }
    ];

    const total = items.reduce((sum, x) => sum + x.count, 0);
    const bar = document.getElementById('statusDistBar');
    const legend = document.getElementById('statusDistLegend');
    if (!bar || !legend) return;

    bar.innerHTML = total === 0
      ? '<div class="dist-seg" style="width:100%;background:var(--border);"></div>'
      : items.filter(x => x.count > 0).map(x => {
          const pct = (x.count * 100 / total).toFixed(2);
          return `<div class="dist-seg" style="width:${pct}%;background:${x.color};" title="${x.label}: ${x.count} (${pct}%)"></div>`;
        }).join('');

    legend.innerHTML = items.map(x => {
      const pct = total > 0 ? Math.round(x.count * 100 / total) : 0;
      return `
        <div class="dist-item">
          <div class="dist-item-head">
            <span class="dist-dot" style="background:${x.color};"></span>
            <span>${x.label}</span>
          </div>
          <div class="dist-num">${x.count}</div>
          <div style="font-size:11px;color:var(--text-muted);">${pct}%</div>
        </div>
      `;
    }).join('');
  },

  async loadRecentActivity() {
    const box = document.getElementById('recentActivityList');
    if (!box || !this.isStaff()) return;
    try {
      const res = await fetch(`${API_BASE}/audit-logs?limit=7`, { headers: authHeaders() });
      if (res.status === 401) {
        this.clearStaffSession();
        this.goToLogin('dashboard', { expired: true });
        return;
      }
      if (!res.ok) throw new Error();
      const logs = await res.json();
      if (!logs || logs.length === 0) {
        box.innerHTML = '<div class="empty-box">Chưa có sự kiện nào. Hãy đặt mượn sách hoặc chạy một kịch bản kiểm thử.</div>';
        return;
      }

      box.innerHTML = logs.map(l => `
        <div class="activity-row">
          <div style="min-width:0;flex:1;">
            <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;margin-bottom:3px;">
              <span class="service-tag ${l.serviceName === 'Library.Worker' ? 'worker' : ''}">${esc(l.serviceName)}</span>
              <strong class="mono">${esc(l.eventType)}</strong>
              ${l.reservationId ? `<button class="text-action mono" data-drawer-order="${esc(l.reservationId)}">#${esc(l.reservationId.slice(0, 8))}</button>` : ''}
            </div>
            <div style="color:var(--text-secondary);">${esc(l.message)}</div>
          </div>
          <span class="num" style="color:var(--text-muted);font-size:11px;white-space:nowrap;">${formatShortDate(l.createdAt)}</span>
        </div>
      `).join('');
    } catch {
      box.innerHTML = '<div class="empty-box" style="color:var(--rose-text);">Không thể tải hoạt động gần đây từ API.</div>';
    }
  },

  async loadDashboard() {
    await Promise.all([this.loadTelemetry(), this.loadRecentActivity()]);
  },

  async loadPrometheusMetrics() {
    const box = document.getElementById('prometheusBox');
    if (!box) return;
    try {
      const res = await fetch(`${API_BASE}/metrics`, { headers: requestHeaders() });
      if (!res.ok) throw new Error(`HTTP ${res.status}`);
      const text = await res.text();
      box.textContent = text || '# Chưa có dữ liệu metrics.';
    } catch (err) {
      box.textContent = `# Không tải được /api/metrics (${err.message || 'API tạm gián đoạn'})`;
    }
  },

  getActiveReaderId() {
    if (this.isStaff()) {
      return document.getElementById('readerSelect')?.value
        || document.getElementById('catalogReaderSelect')?.value
        || '';
    }
    if (this.isReader()) {
      return state.readerUser?.id || '';
    }
    return '';
  },

  getActiveReaderInfo() {
    if (this.isStaff()) {
      const id = this.getActiveReaderId();
      return state.members.find(m => m.id === id) || null;
    }
    if (this.isReader()) {
      return state.readerUser || null;
    }
    return null;
  },

  async loadMembers(preferredId = null) {
    // Tuyệt đối không gọi GET /api/users nếu chưa đăng nhập Thủ thư (tránh 401 & rò rỉ PII).
    if (!this.isStaff()) {
      state.members = [];
      this.syncAuthUi();
      return;
    }

    try {
      const res = await fetch(`${API_BASE}/users`, { headers: authHeaders() });
      if (!res.ok) {
        const err = await res.json().catch(() => ({}));
        if (this.handleHttpRejection(res, err)) return;
        throw new Error(extractErrorMessage(err, 'Không thể tải danh sách bạn đọc.'));
      }
      state.members = await res.json();

      const sideSel = document.getElementById('readerSelect');
      const catSel = document.getElementById('catalogReaderSelect');
      const prev = preferredId || this.getActiveReaderId();

      if (state.members.length === 0) {
        const emptyOpt = '<option value="">Chưa có bạn đọc</option>';
        if (sideSel) sideSel.innerHTML = emptyOpt;
        if (catSel) catSel.innerHTML = emptyOpt;
        this.syncActiveReaderInfo();
        return;
      }

      const optsHtml = state.members.map(m =>
        `<option value="${esc(m.id)}">${esc(m.fullName)}</option>`
      ).join('');

      if (sideSel) sideSel.innerHTML = optsHtml;
      if (catSel) catSel.innerHTML = optsHtml;

      const resolved = (prev && state.members.some(m => m.id === prev))
        ? prev
        : state.members[0].id;

      if (sideSel) sideSel.value = resolved;
      if (catSel) catSel.value = resolved;

      this.syncActiveReaderInfo();
      this.renderVlCurlShowcase();
      this.renderMembers();
    } catch (err) {
      const errOpt = '<option value="">Lỗi kết nối API</option>';
      const sideSel = document.getElementById('readerSelect');
      const catSel = document.getElementById('catalogReaderSelect');
      if (sideSel) sideSel.innerHTML = errOpt;
      if (catSel) catSel.innerHTML = errOpt;
      notify(esc(err.message || 'Không thể tải danh sách bạn đọc từ máy chủ.'), true);
    }
  },

  selectActiveReader(id, { reloadLoans = true } = {}) {
    if (!this.isStaff()) return;
    const sideSel = document.getElementById('readerSelect');
    const catSel = document.getElementById('catalogReaderSelect');
    if (sideSel && sideSel.value !== id) sideSel.value = id;
    if (catSel && catSel.value !== id) catSel.value = id;
    state.userLoanMode = 'all';
    document.querySelectorAll('#userLoanSwitch .pill-option').forEach(b => {
      b.classList.toggle('active', b.getAttribute('data-loan-mode') === 'all');
    });
    this.syncActiveReaderInfo();
    this.renderVlCurlShowcase();
    if (reloadLoans) this.loadUserLoans();
  },

  syncActiveReaderInfo() {
    if (!this.isStaff()) {
      this.renderReaderRoleUi();
      return;
    }
    const id = this.getActiveReaderId();
    const member = state.members.find(m => m.id === id);
    const av = initials(member?.fullName);
    setText('currentAvatar', av);
    setText('catalogReaderAvatar', av);

    const contactText = member
      ? [member.email, member.phoneNumber].filter(Boolean).join(' · ') || 'Thẻ thư viện'
      : 'Vui lòng chọn bạn đọc';
    setText('catalogReaderMeta', contactText);
    setText('readerSubLabel', member ? `${member.fullName} · ${contactText}` : 'Vui lòng chọn bạn đọc');
    const sideBox = document.getElementById('sidebarReaderBox');
    if (sideBox) {
      sideBox.title = member
        ? `Trực quầy · Bạn đọc: ${member.fullName} — Nhấn để đổi`
        : 'Trực quầy · Chọn bạn đọc đặt mượn';
    }
    this.renderMembers();
  },

  chooseMember(id, focusLoans = false) {
    this.selectActiveReader(id, { reloadLoans: false });
    this.switchView('catalog');
    const m = state.members.find(x => x.id === id);
    if (focusLoans) {
      this.focusReaderLoans();
    } else if (m) {
      notify(`Đang thao tác với thẻ của <strong>${esc(m.fullName)}</strong>.`);
    }
  },

  async focusReaderLoans() {
    if (state.activeView !== 'catalog') {
      this.switchView('catalog');
    }
    state.userLoanMode = 'all';
    document.querySelectorAll('#userLoanSwitch .pill-option').forEach(b => {
      b.classList.toggle('active', b.getAttribute('data-loan-mode') === 'all');
    });

    await this.loadUserLoans();

    const panel = document.getElementById('userLoansSurface');
    if (panel) {
      panel.classList.add('is-highlighted');
      panel.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
      clearTimeout(state.highlightTimer);
      state.highlightTimer = setTimeout(() => panel.classList.remove('is-highlighted'), 2000);
    }
  },

  renderMembers() {
    const grid = document.getElementById('memberGrid');
    if (!grid) return;
    const activeId = this.getActiveReaderId();

    if (state.members.length === 0) {
      grid.innerHTML = '<div class="empty-box">Chưa có bạn đọc nào được đăng ký.</div>';
      return;
    }

    grid.innerHTML = state.members.map(m => {
      const isCurrent = m.id === activeId;
      return `
        <div class="member-card ${isCurrent ? 'active' : ''}">
          <div style="display:flex;align-items:center;gap:12px;">
            <div class="reader-avatar" style="width:36px;height:36px;font-size:12px;">${esc(initials(m.fullName))}</div>
            <div style="min-width:0;">
              <div style="font-weight:600;font-size:14px;">${esc(m.fullName)}</div>
              <div style="font-size:12px;color:var(--text-muted);word-break:break-word;">${esc(m.email || 'Chưa cập nhật email')}</div>
            </div>
          </div>

          <div style="font-size:12px;color:var(--text-secondary);background:var(--bg-subtle);padding:11px 14px;border-radius:16px;border:1px solid var(--border);">
            <div style="display:flex;justify-content:space-between;align-items:center;gap:8px;">
              <span>Điện thoại: <strong>${esc(m.phoneNumber || '—')}</strong></span>
              <button class="text-action" data-copy-value="${esc(m.id)}" data-copy-label="Mã bạn đọc">Sao chép ID</button>
            </div>
            <div class="mono" style="color:var(--text-muted);margin-top:4px;word-break:break-all;font-size:11px;">${esc(m.id)}</div>
          </div>

          <div style="display:flex;gap:8px;align-items:center;">
            <button class="btn btn-sm ${isCurrent ? 'btn-outline' : 'btn-primary'}" style="flex:1;" data-choose-member="${esc(m.id)}">
              ${isCurrent ? 'Đang chọn thẻ' : 'Chọn để đặt sách'}
            </button>
            <button class="btn btn-sm btn-outline" style="flex:1;" data-view-member-loans="${esc(m.id)}">
              Xem phiếu mượn
            </button>
          </div>
        </div>
      `;
    }).join('');
  },

  /* Live 4-Step Async Pipeline Tracker */
  toggleTracker() {
    state.tracker.collapsed = !state.tracker.collapsed;
    this.renderPipelineTracker();
  },

  applyTrackerStep(num, visualState, metaText) {
    const box = document.getElementById(`ptStep${num}`);
    const numEl = document.getElementById(`ptStep${num}Num`);
    const metaEl = document.getElementById(`ptStep${num}Meta`);
    if (!box || !numEl || !metaEl) return;

    box.className = 'p-step' + (visualState ? ` ${visualState}` : '');
    if (visualState === 'is-done') numEl.textContent = '✓';
    else if (visualState === 'is-error') numEl.textContent = '✕';
    else if (visualState === 'is-warn') numEl.textContent = '!';
    else numEl.textContent = String(num);
    metaEl.textContent = metaText;
  },

  renderPipelineTracker() {
    const t = state.tracker;
    const root = document.getElementById('pipelineTracker');
    if (!root) return;

    const isRunning = t.phase === 'submitting' || t.phase === 'queued' || t.phase === 'deferred';
    const isRejected = t.phase === 'done' && t.status === 'Rejected';
    const isSuccess = t.phase === 'done' && !isRejected;
    const isFailed = t.phase === 'error' || isRejected;

    root.classList.toggle('is-collapsed', t.collapsed);
    root.classList.toggle('is-running', isRunning);
    root.classList.toggle('is-success', isSuccess);
    root.classList.toggle('is-failed', isFailed);

    setText('ptToggleBtn', t.collapsed ? 'Mở rộng' : 'Thu gọn');

    const badge = document.getElementById('ptStatusBadge');
    const metaEl = document.getElementById('ptMeta');
    const traceChip = document.getElementById('ptTraceChip');
    const inspectBtn = document.getElementById('ptInspectBtn');
    const footer = document.getElementById('ptFooter');

    if (traceChip) {
      if (t.correlationId) {
        traceChip.style.display = 'inline-flex';
        traceChip.setAttribute('data-copy-value', t.correlationId);
        traceChip.textContent = `Trace: ${t.correlationId.length > 16 ? t.correlationId.slice(0, 16) + '…' : t.correlationId}`;
      } else {
        traceChip.style.display = 'none';
      }
    }

    if (inspectBtn) {
      inspectBtn.style.display = t.id ? 'inline-flex' : 'none';
    }

    if (t.phase === 'idle') {
      if (badge) {
        badge.className = 'badge badge-Returned';
        badge.textContent = 'Sẵn sàng';
      }
      if (metaEl) {
        metaEl.innerHTML = 'Nhấn <strong>"Đặt mượn"</strong> ở bất kỳ đầu sách nào để theo dõi trực tiếp qua API → RabbitMQ → Worker.';
      }
      this.applyTrackerStep(1, '', 'Chờ gửi POST /reservations');
      this.applyTrackerStep(2, '', 'Outbox + Publisher Confirms');
      this.applyTrackerStep(3, '', 'Atomic SQL chống âm kho');
      this.applyTrackerStep(4, '', 'Cập nhật trực tiếp qua SSE');
      if (footer) footer.style.display = 'none';
      return;
    }

    const shortId = t.id ? ` · #${t.id.slice(0, 8)}` : '';
    const burstSuffix = t.burstNote ? ` · ${t.burstNote}` : '';
    if (metaEl) {
      metaEl.innerHTML = `<strong>${esc(t.bookTitle || 'Sách thư viện')}</strong> · Bạn đọc: <strong>${esc(t.userName || '—')}</strong>${esc(shortId)}${esc(burstSuffix)}`;
    }

    if (t.phase === 'submitting') {
      if (badge) {
        badge.className = 'badge badge-Pending';
        badge.textContent = 'Đang gửi API...';
      }
      this.applyTrackerStep(1, 'is-active', 'Đang gửi POST /reservations + Idempotency-Key...');
      this.applyTrackerStep(2, '', 'Chờ xác nhận Publish RabbitMQ');
      this.applyTrackerStep(3, '', 'Chờ Worker nhận bản tin');
      this.applyTrackerStep(4, '', 'Chờ kết quả duyệt');
      if (footer) footer.style.display = 'none';
      return;
    }

    if (t.phase === 'error') {
      if (badge) {
        badge.className = 'badge badge-Rejected';
        badge.textContent = 'Gửi thất bại';
      }
      this.applyTrackerStep(1, 'is-error', t.errorMessage || 'API từ chối hoặc lỗi kết nối');
      this.applyTrackerStep(2, '', 'Không phát tin');
      this.applyTrackerStep(3, '', 'Chưa xử lý');
      this.applyTrackerStep(4, '', 'Kết thúc');
      if (footer) {
        footer.style.display = 'flex';
        footer.innerHTML = `<span style="color:var(--rose-text);font-weight:600;">Lỗi: ${esc(t.errorMessage || 'Không gửi được yêu cầu đặt mượn.')}</span>`;
      }
      return;
    }

    if (t.phase === 'queued') {
      if (badge) {
        badge.className = 'badge badge-Pending';
        badge.textContent = 'Pending · Chờ Worker';
      }
      this.applyTrackerStep(1, 'is-done', `${t.replayed ? '200 Replayed' : '202 Accepted'} · ${formatShortDate(t.createdAt)}`);
      this.applyTrackerStep(2, 'is-done', 'Đã xác nhận Publish + Outbox');
      this.applyTrackerStep(3, 'is-active', 'Worker đang nhận tin & kiểm tra kho...');
      this.applyTrackerStep(4, '', 'Đang chờ Reserved / Rejected...');
      if (footer) {
        footer.style.display = 'flex';
        footer.innerHTML = '<span>Yêu cầu đã vào hàng đợi RabbitMQ — đang lắng nghe cập nhật từ Worker qua SSE...</span>';
      }
      return;
    }

    if (t.phase === 'deferred') {
      if (badge) {
        badge.className = 'badge badge-Pending';
        badge.textContent = 'Pending · Lưu Outbox';
      }
      this.applyTrackerStep(1, 'is-done', `202 Accepted · ${formatShortDate(t.createdAt)}`);
      this.applyTrackerStep(2, 'is-warn', 'RabbitMQ tạm gián đoạn — đã lưu Outbox');
      this.applyTrackerStep(3, 'is-active', 'Chờ Worker Outbox Relay / Quét bù CSDL...');
      this.applyTrackerStep(4, '', 'Sẽ tự cập nhật ngay khi xử lý xong');
      if (footer) {
        footer.style.display = 'flex';
        footer.innerHTML = '<span style="color:var(--amber-text);">Transactional Outbox đang giữ an toàn phiếu chờ RabbitMQ phục hồi.</span>';
      }
      return;
    }

    // phase === 'done'
    if (badge) {
      badge.className = `badge badge-${esc(t.status || 'Reserved')}`;
      badge.textContent = statusText(t.status || 'Reserved');
    }

    this.applyTrackerStep(1, 'is-done', `${t.replayed ? '200 Replayed' : '202 Accepted'} · ${formatShortDate(t.createdAt)}`);
    this.applyTrackerStep(2, 'is-done', t.queued === false ? 'Outbox Relay → Worker' : 'RabbitMQ Publisher Confirms');
    this.applyTrackerStep(
      3,
      'is-done',
      t.availableCopies !== null && t.availableCopies !== undefined
        ? `Đã kiểm kho · Còn ${t.availableCopies} bản`
        : 'Worker đã kiểm tra kho (Atomic SQL)'
    );

    if (isRejected) {
      this.applyTrackerStep(4, 'is-error', `Rejected · ${t.processedAt ? formatShortDate(t.processedAt) : 'Đã từ chối'}`);
    } else {
      this.applyTrackerStep(4, 'is-done', `${statusText(t.status)}${t.processedAt ? ` · ${formatShortDate(t.processedAt)}` : ''}`);
    }

    if (footer) {
      const elapsed = formatElapsedMs(t.createdAt, t.processedAt);
      const holdHint = t.status === 'Reserved' && t.holdExpiresAtUtc
        ? ` · Hạn giữ: <strong>${formatShortDate(t.holdExpiresAtUtc)}</strong>`
        : '';
      footer.style.display = 'flex';
      footer.innerHTML = `
        <span><strong>Kết quả:</strong> ${esc(t.reasonMessage || statusText(t.status))}${holdHint}</span>
        ${elapsed ? `<span class="num" style="color:var(--text-muted);white-space:nowrap;">Thời gian xử lý: <strong>${esc(elapsed)}</strong></span>` : ''}
      `;
    }
  },

  async syncTrackedReservation() {
    const t = state.tracker;
    if (!t.id || t.phase === 'idle' || t.phase === 'submitting' || t.phase === 'error') return false;
    if (t.syncPromise) return t.syncPromise;

    const trackedId = t.id;
    t.syncPromise = (async () => {
      try {
        const res = await fetch(`${API_BASE}/reservations/${encodeURIComponent(trackedId)}`, { headers: requestHeaders() });
        if (!res.ok || state.tracker.id !== trackedId) return false;
        const d = await res.json();

        t.bookTitle = d.bookTitle || t.bookTitle;
        t.userName = d.userName || t.userName;
        t.correlationId = d.correlationId || t.correlationId;
        t.status = d.status || t.status;
        t.reasonMessage = d.reasonMessage || t.reasonMessage;
        t.createdAt = d.createdAt || t.createdAt;
        t.processedAt = d.processedAt || t.processedAt;
        t.holdExpiresAtUtc = d.holdExpiresAtUtc || t.holdExpiresAtUtc;
        if (d.availableCopies !== undefined && d.availableCopies !== null) {
          t.availableCopies = d.availableCopies;
        }

        if (d.status && d.status !== 'Pending') {
          const wasWaiting = t.phase !== 'done';
          t.phase = 'done';
          clearTimeout(t.pollTimer);
          if (wasWaiting) {
            clearTimeout(state.pollTimer);
            await Promise.all([
              this.loadBooks(),
              this.loadUserLoans(),
              this.loadTelemetry(),
              state.activeView === 'manage' ? this.loadAllOrders() : Promise.resolve(),
              state.activeView === 'dashboard' ? this.loadRecentActivity() : Promise.resolve()
            ]);
          }
          this.renderPipelineTracker();
          return true;
        }

        this.renderPipelineTracker();
        return false;
      } catch {
        return false;
      } finally {
        t.syncPromise = null;
      }
    })();

    return t.syncPromise;
  },

  scheduleTrackerPoll(id, attempt = 0) {
    clearTimeout(state.tracker.pollTimer);
    const delays = [260, 450, 700, 1000, 1400];
    const delay = delays[Math.min(attempt, delays.length - 1)];

    state.tracker.pollTimer = setTimeout(async () => {
      if (state.tracker.id !== id) return;
      const done = await this.syncTrackedReservation();
      if (!done && attempt < 18 && state.tracker.id === id) {
        this.scheduleTrackerPoll(id, attempt + 1);
      }
    }, delay);
  },

  async loadBooks() {
    const wrap = document.getElementById('bookCatalog');
    try {
      const kw = document.getElementById('bookSearch')?.value.trim() || '';
      const params = new URLSearchParams();
      if (kw) params.set('search', kw);
      if (state.bookAvailOnly) params.set('availableOnly', 'true');

      const qs = params.toString();
      const res = await fetch(`${API_BASE}/books${qs ? `?${qs}` : ''}`, { headers: requestHeaders() });
      if (!res.ok) {
        const err = await res.json().catch(() => ({}));
        throw new Error(extractErrorMessage(err, 'Không tải được danh mục sách từ Library API.'));
      }
      state.books = await res.json();
      if (!kw && !state.bookAvailOnly) {
        state.allBooks = state.books;
        setText('badgeBooks', `${state.books.length}`);
        this.renderVlCurlShowcase();
      }

      if (!wrap) return;
      if (state.books.length === 0) {
        wrap.innerHTML = '<div class="empty-box">Không tìm thấy đầu sách phù hợp với bộ lọc hiện tại.</div>';
        return;
      }

      wrap.innerHTML = state.books.map(b => {
        const out = b.availableCopies <= 0;
        const low = !out && b.availableCopies === 1;
        const topCls = out ? 'is-out' : (low ? 'is-low' : 'is-ok');
        const stockCls = out ? 'empty' : (low ? 'low' : '');
        const pct = b.totalCopies > 0
          ? Math.min(100, Math.max(0, Math.round(b.availableCopies * 100 / b.totalCopies)))
          : 0;
        const pillText = out
          ? `Hết sách · 0 / ${b.totalCopies}`
          : `Còn ${b.availableCopies} / ${b.totalCopies} bản`;
        const meterText = out
          ? '0% · Tạm hết'
          : (low
            ? (b.totalCopies === 1 ? `${pct}% · Chỉ còn 1 bản` : `${pct}% · Sắp hết`)
            : `${pct}% sẵn sàng`);

        return `
          <article class="book-card">
            <div class="book-card-top ${topCls}">
              <span class="book-isbn mono">ISBN ${esc(b.isbn || '—')}</span>
              <span class="book-avail-pill num ${stockCls}">${esc(pillText)}</span>
            </div>
            <div class="book-card-body">
              <h3 class="book-heading" data-open-book="${esc(b.id)}">${esc(b.title)}</h3>
              <div class="book-byline">${esc(b.author || 'Chưa rõ tác giả')}</div>
              <p class="book-summary">${esc(b.description || 'Tài liệu chuyên khảo thư viện.')}</p>
              <div class="book-meter">
                <div class="book-meter-head">
                  <span>Khả dụng</span>
                  <span class="stock-text num ${stockCls}">${esc(meterText)}</span>
                </div>
                <div class="book-meter-track">
                  <div class="book-meter-fill ${stockCls}" style="width:${pct}%"></div>
                </div>
              </div>
            </div>
            <div class="book-card-footer">
              <button class="btn ${out ? 'btn-outline' : 'btn-primary'} btn-sm book-reserve-btn" data-reserve-book="${esc(b.id)}">
                ${out ? 'Đặt thử (Hết sách)' : 'Đặt mượn'}
              </button>
              <button class="btn btn-outline btn-sm" data-open-book="${esc(b.id)}">Chi tiết</button>
              <button class="btn btn-outline btn-sm mono book-burst-btn admin-only" data-burst-book="${esc(b.id)}" data-burst-count="3" title="Gửi song song 3 yêu cầu đặt mượn để kiểm thử tranh chấp">3×</button>
            </div>
          </article>
        `;
      }).join('');
    } catch (err) {
      if (wrap) {
        wrap.innerHTML = `<div class="empty-box" style="color:var(--rose-text);">${esc(err.message || 'Không tải được danh mục sách.')}</div>`;
      }
    }
  },

  async openBookDetail(bookId) {
    try {
      const res = await fetch(`${API_BASE}/books/${bookId}`, { headers: requestHeaders() });
      const data = await res.json().catch(() => ({}));
      if (!res.ok) {
        notify(esc(extractErrorMessage(data, 'Không tải được chi tiết đầu sách.')), true);
        return;
      }
      const b = data;
      setText('detailSheetTitle', 'Chi tiết đầu sách & Tồn kho');

      const activeHolders = Array.isArray(b.activeHolders) ? b.activeHolders : [];
      let holdersHtml = '<div style="font-size:12.5px;color:var(--text-muted);">Hiện chưa có bản sách nào đang được giữ hoặc mượn.</div>';
      if (this.isStaff()) {
        if (activeHolders.length > 0) {
          holdersHtml = activeHolders.map(h => `
            <div style="display:flex;justify-content:space-between;align-items:center;padding:7px 0;border-bottom:1px solid var(--border);font-size:12.5px;">
              <span>${esc(h.userName)} (<button class="text-action mono" data-drawer-order="${esc(h.id)}">#${esc(h.id.slice(0, 8))}</button>)</span>
              <span class="badge badge-${esc(h.status)}">${esc(h.status)}</span>
            </div>
          `).join('');
        }
      } else if (activeHolders.length > 0) {
        const ownHolders = this.isReader()
          ? activeHolders.filter(h => (h.userId && h.userId === state.readerUser?.id) || (state.userLoans.some(l => l.id === h.id)))
          : [];
        const otherCount = Math.max(0, activeHolders.length - ownHolders.length);
        const ownHtml = ownHolders.map(h => `
          <div style="display:flex;justify-content:space-between;align-items:center;padding:7px 0;border-bottom:1px solid var(--border);font-size:12.5px;">
            <span>Phiếu của bạn (<button class="text-action mono" data-drawer-order="${esc(h.id)}">#${esc(h.id.slice(0, 8))}</button>)</span>
            <span class="badge badge-${esc(h.status)}">${esc(h.status)}</span>
          </div>
        `).join('');
        const anonHtml = otherCount > 0
          ? `<div style="font-size:12.5px;color:var(--text-muted);padding-top:${ownHolders.length ? '7px' : '0'};">Hiện có <strong>${otherCount}</strong> bản đang được bạn đọc khác giữ hoặc mượn (ẩn danh tính để bảo vệ riêng tư).</div>`
          : '';
        holdersHtml = ownHtml + anonHtml;
      }

      const staffEditHtml = this.isStaff()
        ? `
          <div style="border:1px solid var(--border);border-radius:18px;padding:16px;margin-top:16px;background:var(--bg-subtle);">
            <label for="editCopiesInput" style="display:block;font-size:12px;font-weight:600;margin-bottom:8px;">
              Điều chỉnh tổng số bản lưu kho (Thủ thư)
            </label>
            <div style="display:flex;gap:8px;">
              <input type="number" id="editCopiesInput" class="text-input plain num" value="${b.totalCopies}" min="1" max="500">
              <button type="button" class="btn btn-primary" data-save-book-copies="${esc(b.id)}">Lưu</button>
            </div>
            <div style="display:flex;justify-content:space-between;align-items:center;margin-top:10px;font-size:11.5px;color:var(--text-muted);">
              <span class="mono">${esc(b.id)}</span>
              <button class="text-action" data-copy-value="${esc(b.id)}" data-copy-label="Mã sách">Sao chép mã</button>
            </div>
          </div>
        `
        : `
          <div style="display:flex;flex-wrap:wrap;justify-content:space-between;align-items:center;gap:10px;margin-top:16px;padding-top:14px;border-top:1px solid var(--border);">
            <button type="button" class="btn btn-primary" data-drawer-reserve-book="${esc(b.id)}">
              ${b.availableCopies > 0 ? 'Đặt mượn cuốn sách này' : 'Đặt thử (Hết sách)'}
            </button>
            <button type="button" class="chip" data-copy-value="${esc(b.id)}" data-copy-label="Mã sách">ID: ${esc(b.id.slice(0, 12))}…</button>
          </div>
        `;

      const body = document.getElementById('detailSheetBody');
      if (body) {
        body.innerHTML = `
          <div style="margin-bottom:14px;">
            <h4 style="margin:0 0 4px;font-size:16px;font-weight:700;">${esc(b.title)}</h4>
            <div style="font-size:12.5px;color:var(--text-muted);">
              Tác giả: <strong>${esc(b.author)}</strong> · <span class="mono">ISBN ${esc(b.isbn || '—')}</span>
            </div>
          </div>

          <p style="font-size:13px;color:var(--text-secondary);line-height:1.6;padding-bottom:14px;border-bottom:1px solid var(--border);">
            ${esc(b.description || 'Chưa có mô tả cho cuốn sách này.')}
          </p>

          <div class="num" style="display:grid;grid-template-columns:repeat(3,1fr);gap:10px;margin:14px 0;">
            <div style="border:1px solid var(--border);border-radius:16px;padding:13px;background:var(--bg-subtle);">
              <div style="font-size:11px;color:var(--text-muted);">Khả dụng</div>
              <div style="font-size:19px;font-weight:700;color:${b.availableCopies <= 0 ? 'var(--rose-text)' : (b.availableCopies === 1 ? 'var(--amber-text)' : 'var(--emerald-text)')};margin-top:2px;">${b.availableCopies}/${b.totalCopies}</div>
            </div>
            <div style="border:1px solid var(--border);border-radius:16px;padding:13px;background:var(--bg-subtle);">
              <div style="font-size:11px;color:var(--text-muted);">Đang giữ chỗ</div>
              <div style="font-size:19px;font-weight:700;margin-top:2px;">${b.reservedCount ?? 0}</div>
            </div>
            <div style="border:1px solid var(--border);border-radius:16px;padding:13px;background:var(--bg-subtle);">
              <div style="font-size:11px;color:var(--text-muted);">Đang mượn</div>
              <div style="font-size:19px;font-weight:700;margin-top:2px;">${b.borrowedCount ?? 0}</div>
            </div>
          </div>

          <div style="margin:14px 0;">
            <div style="font-size:12.5px;font-weight:600;margin-bottom:6px;">Phiếu đang giữ / mượn cuốn sách này</div>
            ${holdersHtml}
          </div>

          ${staffEditHtml}
        `;
      }
      this.openSheet('detailSheet');
    } catch {
      notify('Không thể kết nối tới API để tải chi tiết đầu sách.', true);
    }
  },

  async saveBookCopies(bookId) {
    const totalCopies = parseInt(document.getElementById('editCopiesInput')?.value, 10);
    if (isNaN(totalCopies) || totalCopies < 1) {
      notify('Tổng số bản phải lớn hơn hoặc bằng 1.', true);
      return;
    }

    try {
      const res = await fetch(`${API_BASE}/books/${bookId}`, {
        method: 'PUT',
        headers: authHeaders({ 'Content-Type': 'application/json' }),
        body: JSON.stringify({ totalCopies })
      });
      const data = await res.json().catch(() => ({}));
      if (this.handleHttpRejection(res, data, 'Vui lòng đăng nhập thủ thư để cập nhật số lượng bản sách.')) return;
      if (!res.ok) {
        notify(esc(extractErrorMessage(data, 'Không thể cập nhật số lượng bản.')), true);
        return;
      }
      this.closeSheets();
      notify(`Đã cập nhật tổng số lượng thành <strong>${totalCopies} quyển</strong>.`);
      await this.refreshAll();
    } catch {
      notify('Lỗi kết nối tới Library API khi cập nhật số bản.', true);
    }
  },

  async reserveSingle(bookId) {
    if (this.isGuest()) {
      notify('Vui lòng <strong>đăng nhập Bạn đọc</strong> để đặt mượn sách. Đang chuyển tới trang đăng nhập...');
      setTimeout(() => this.goToLogin('catalog', { mode: 'reader' }), 550);
      return;
    }

    const userId = this.getActiveReaderId();
    if (!userId) {
      notify('Vui lòng chọn bạn đọc trước khi đặt sách.', true);
      return;
    }

    const book = state.books.find(b => b.id === bookId);
    const reader = this.getActiveReaderInfo();
    const idempotencyKey = newTokenId('idem');

    clearTimeout(state.tracker.pollTimer);
    Object.assign(state.tracker, {
      collapsed: false,
      phase: 'submitting',
      id: null,
      bookTitle: book?.title || 'Đầu sách đang chọn',
      userName: reader?.fullName || 'Bạn đọc',
      correlationId: '',
      status: 'Pending',
      queued: null,
      replayed: false,
      reasonMessage: '',
      availableCopies: null,
      createdAt: null,
      processedAt: null,
      holdExpiresAtUtc: null,
      errorMessage: '',
      burstNote: '',
      syncPromise: null
    });
    this.renderPipelineTracker();

    try {
      const res = await fetch(`${API_BASE}/reservations`, {
        method: 'POST',
        headers: activeAuthHeaders({
          'Content-Type': 'application/json',
          'Idempotency-Key': idempotencyKey
        }),
        body: JSON.stringify({ bookId, userId })
      });
      const data = await res.json().catch(() => ({}));
      if (this.handleHttpRejection(res, data)) {
        state.tracker.phase = 'error';
        state.tracker.errorMessage = extractErrorMessage(data, `HTTP ${res.status}`);
        this.renderPipelineTracker();
        return;
      }
      if (!res.ok) {
        const msg = extractErrorMessage(data, 'Không gửi được yêu cầu đặt sách.');
        state.tracker.phase = 'error';
        state.tracker.errorMessage = msg;
        this.renderPipelineTracker();
        notify(esc(msg), true);
        return;
      }

      const lookupEl = document.getElementById('lookupInput');
      if (lookupEl) lookupEl.value = data.id;

      const replayed = res.headers.get('Idempotency-Replayed') === 'true' || data.idempotencyReplayed === true;
      const queued = data.queued !== false;
      const statusHint = replayed
        ? '<code>200 Replayed</code> (Chặn gửi trùng)'
        : (!queued ? '<code>202 Accepted</code> (Outbox chờ phục hồi)' : '<code>202 Accepted</code> (Outbox + RabbitMQ)');
      notify(`${statusHint} · Phiếu <code>#${esc(data.id.slice(0, 8))}</code> · Key <code>${esc(idempotencyKey)}</code>`);

      Object.assign(state.tracker, {
        id: data.id,
        bookTitle: data.bookTitle || state.tracker.bookTitle,
        userName: data.userName || state.tracker.userName,
        correlationId: data.correlationId || '',
        status: data.status || 'Pending',
        queued,
        replayed,
        createdAt: data.createdAt || new Date().toISOString(),
        phase: (data.status && data.status !== 'Pending')
          ? 'done'
          : (queued ? 'queued' : 'deferred')
      });
      this.renderPipelineTracker();

      if (state.tracker.phase !== 'done') {
        this.scheduleTrackerPoll(data.id, 0);
      }

      await Promise.all([this.loadBooks(), this.loadUserLoans(), this.loadTelemetry()]);
      this.startFallbackPolling();
    } catch {
      state.tracker.phase = 'error';
      state.tracker.errorMessage = 'Không thể kết nối tới Library API.';
      this.renderPipelineTracker();
      notify('Lỗi kết nối tới máy chủ API.', true);
    }
  },

  async reserveBurst(bookId, count = 3, bookTitle = '') {
    if (this.isGuest()) {
      notify('Vui lòng <strong>đăng nhập Bạn đọc</strong> hoặc <strong>Thủ thư</strong> trước khi đặt sách.');
      setTimeout(() => this.goToLogin('catalog', { mode: 'reader' }), 550);
      return null;
    }

    const userId = this.getActiveReaderId();
    if (!userId) {
      notify('Vui lòng chọn bạn đọc trước khi gửi yêu cầu.', true);
      return null;
    }

    const book = state.books.find(b => b.id === bookId);
    const reader = this.getActiveReaderInfo();

    try {
      const jobs = Array.from({ length: count }, async () => {
        const res = await fetch(`${API_BASE}/reservations`, {
          method: 'POST',
          headers: activeAuthHeaders({
            'Content-Type': 'application/json',
            'Idempotency-Key': newTokenId('burst')
          }),
          body: JSON.stringify({ bookId, userId })
        });
        const data = await res.json().catch(() => ({}));
        return { ok: res.ok, status: res.status, data };
      });

      const results = await Promise.all(jobs);
      const okList = results.filter(r => r.ok);
      const failList = results.filter(r => !r.ok);

      if (okList.length === 0) {
        const firstErr = extractErrorMessage(failList[0]?.data, `Tất cả ${count} yêu cầu thất bại (HTTP ${failList[0]?.status ?? 'ERR'}).`);
        notify(esc(firstErr), true);
        return results;
      }

      const first = okList[0].data;
      if (first && first.id) {
        clearTimeout(state.tracker.pollTimer);
        Object.assign(state.tracker, {
          collapsed: false,
          phase: first.queued === false ? 'deferred' : 'queued',
          id: first.id,
          bookTitle: first.bookTitle || book?.title || bookTitle || 'Sách thư viện',
          userName: first.userName || reader?.fullName || 'Bạn đọc',
          correlationId: first.correlationId || '',
          status: first.status || 'Pending',
          queued: first.queued !== false,
          replayed: false,
          reasonMessage: '',
          availableCopies: null,
          createdAt: first.createdAt || new Date().toISOString(),
          processedAt: null,
          holdExpiresAtUtc: null,
          errorMessage: '',
          burstNote: `Theo dõi phiếu 1/${okList.length} gửi đồng thời`,
          syncPromise: null
        });
        this.renderPipelineTracker();
        this.scheduleTrackerPoll(first.id, 0);
      }

      const titleHint = bookTitle ? ` cho <strong>${esc(bookTitle)}</strong>` : '';
      if (failList.length > 0) {
        notify(`Đã tiếp nhận <strong>${okList.length}/${count}</strong> yêu cầu${titleHint} (${failList.length} lỗi).`, true);
      } else {
        notify(`Đã đẩy đồng thời <strong>${okList.length} yêu cầu đặt mượn</strong>${titleHint} vào hàng đợi xử lý.`);
      }

      await Promise.all([this.loadBooks(), this.loadUserLoans(), this.loadTelemetry()]);
      this.startFallbackPolling();
      return results;
    } catch {
      notify('Không thể kết nối tới API để gửi yêu cầu đồng thời.', true);
      return null;
    }
  },

  startFallbackPolling() {
    clearTimeout(state.pollTimer);
    let count = 0;

    const step = async () => {
      count++;
      await this.refreshActiveViews();
      const hasPending = state.userLoans.some(x => x.status === 'Pending');
      if (hasPending && count < 22) {
        state.pollTimer = setTimeout(step, 1600);
      }
    };
    state.pollTimer = setTimeout(step, 1100);
  },

  mergeRecentOrders(items) {
    if (!Array.isArray(items) || items.length === 0) return;
    const map = new Map(state.recentOrders.map(x => [x.id, x]));
    for (const r of items) {
      if (r && r.id) map.set(r.id, r);
    }
    state.recentOrders = Array.from(map.values())
      .sort((a, b) => new Date(b.createdAt || 0) - new Date(a.createdAt || 0))
      .slice(0, 6);
    if (state.activeView === 'lookup') this.renderLookupRecentChips();
  },

  async ensureLookupRecentChips() {
    this.renderLookupRecentChips();
    if (state.recentOrders.length > 0 || this.isGuest()) return;
    try {
      if (this.isStaff()) {
        const res = await fetch(`${API_BASE}/reservations?page=1&pageSize=5`, { headers: authHeaders() });
        if (!res.ok) return;
        const items = await res.json().catch(() => []);
        this.mergeRecentOrders(items);
      } else if (this.isReader()) {
        const userId = state.readerUser?.id;
        if (!userId) return;
        const res = await fetch(`${API_BASE}/users/${userId}/reservations`, { headers: readerAuthHeaders() });
        if (!res.ok) return;
        const items = await res.json().catch(() => []);
        this.mergeRecentOrders(items);
      }
    } catch {
      // Bỏ qua khi API tạm gián đoạn.
    }
  },

  renderLookupRecentChips() {
    const box = document.getElementById('lookupRecentChips');
    if (!box) return;
    if (state.recentOrders.length === 0) {
      box.innerHTML = '';
      return;
    }
    box.innerHTML = `<span>Phiếu gần đây:</span>` + state.recentOrders.slice(0, 5).map(r => `
      <button type="button" class="chip" data-inspect-order="${esc(r.id)}" title="${esc(r.bookTitle || '')}">
        #${esc(r.id.slice(0, 8))} · ${esc(r.status)}
      </button>
    `).join('');
  },

  renderGuestLoansEmptyState(box) {
    box.innerHTML = `
      <div class="guest-loans-lock">
        <div class="guest-loans-lock-icon" aria-hidden="true">
          <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="11" width="18" height="11" rx="2"/><path d="M7 11V7a5 5 0 0 1 10 0v4"/></svg>
        </div>
        <div class="guest-loans-lock-title">Dữ liệu mượn sách được bảo vệ riêng tư</div>
        <p class="guest-loans-lock-desc">Đăng nhập tài khoản Bạn đọc để xem danh sách sách đã đặt, đang mượn và hạn trả của riêng bạn.</p>
        <div class="guest-loans-lock-actions">
          <a href="/login?mode=reader&amp;next=catalog" class="btn btn-primary btn-sm">Đăng nhập Bạn đọc</a>
          <a href="/login?mode=register&amp;next=catalog" class="btn btn-outline btn-sm">Đăng ký thẻ</a>
        </div>
      </div>
    `;
  },

  async loadUserLoans() {
    const box = document.getElementById('userLoanList');
    if (!box) return false;

    if (this.isGuest()) {
      state.userLoans = [];
      this.renderGuestLoansEmptyState(box);
      setText('userLoanCountBadge', '0');
      setText('readerSelfLoanCount', '0');
      setText('catalogReaderLoanCount', '0');
      return false;
    }

    const userId = this.getActiveReaderId();
    if (!userId) {
      box.innerHTML = '<div class="empty-box">Chưa chọn thẻ bạn đọc.</div>';
      setText('userLoanCountBadge', '0');
      setText('readerSelfLoanCount', '0');
      setText('catalogReaderLoanCount', '0');
      return false;
    }

    try {
      const params = new URLSearchParams();
      if (state.userLoanMode === 'active') params.set('activeOnly', 'true');
      else if (state.userLoanMode !== 'all') params.set('status', state.userLoanMode);

      const qs = params.toString() ? `?${params.toString()}` : '';
      const res = await fetch(`${API_BASE}/users/${userId}/reservations${qs}`, { headers: activeAuthHeaders() });
      if (!res.ok) {
        const err = await res.json().catch(() => ({}));
        if (res.status === 401 && this.isReader()) {
          this.clearReaderSession();
          this.renderGuestLoansEmptyState(box);
          notify('Phiên Bạn đọc đã hết hạn, vui lòng đăng nhập lại.', true);
          return false;
        }
        throw new Error(extractErrorMessage(err, 'Không tải được danh sách phiếu của bạn đọc.'));
      }
      const items = await res.json();
      state.userLoans = items;
      this.mergeRecentOrders(items);

      setText('userLoanCountBadge', `${items.length}`);
      if (state.userLoanMode === 'all') {
        setText('readerSelfLoanCount', `${items.length}`);
        setText('catalogReaderLoanCount', `${items.length}`);
      }

      if (items.length === 0) {
        box.innerHTML = '<div class="empty-box">Chưa có phiếu đặt hoặc sách đang mượn trong bộ lọc này.</div>';
        return false;
      }

      box.innerHTML = items.map(r => {
        const policyBadge = this.renderPolicyHint(r);
        return `
          <div class="loan-item">
            <div class="loan-header">
              <strong style="font-size:13px;">${esc(r.bookTitle || 'Sách thư viện')}</strong>
              <span class="badge badge-${esc(r.status)}">${esc(statusText(r.status))}</span>
            </div>
            <div class="loan-note">${esc(r.reasonMessage || 'Đang chờ Worker kiểm tra số bản khả dụng...')}</div>
            ${policyBadge}
            <div class="loan-meta">
              <span>
                Phiếu: <button class="text-action mono" data-drawer-order="${esc(r.id)}">#${esc(r.id.slice(0, 8))}</button>
              </span>
              <span class="num">${formatShortDate(r.createdAt)}</span>
            </div>
            ${this.renderLoanButtons(r)}
          </div>
        `;
      }).join('');

      return items.some(x => x.status === 'Pending');
    } catch (err) {
      box.innerHTML = `<div class="empty-box" style="color:var(--rose-text);">${esc(err.message || 'Lỗi tải danh sách phiếu.')}</div>`;
      return false;
    }
  },

  renderPolicyHint(r) {
    const renewalCount = r.renewalCount ?? 0;
    const renewBadge = renewalCount > 0
      ? ` <span class="badge badge-Renewed num" title="Đã gia hạn ${renewalCount}/2 lần">GH ${renewalCount}/2</span>`
      : '';
    if (r.isOverdue) {
      return `<div style="margin:4px 0;display:flex;flex-wrap:wrap;gap:6px;align-items:center;"><span class="badge badge-Overdue">Quá hạn trả (${formatShortDate(r.dueAtUtc)})</span>${renewBadge}</div>`;
    }
    if (r.status === 'Borrowed' && r.dueAtUtc) {
      return `<div style="font-size:11.5px;color:var(--emerald-text);margin:3px 0;display:flex;flex-wrap:wrap;gap:6px;align-items:center;"><span>Hạn trả sách: <strong class="num">${formatShortDate(r.dueAtUtc)}</strong></span>${renewBadge}</div>`;
    }
    if (r.status === 'Reserved' && r.holdExpiresAtUtc) {
      return `<div style="font-size:11.5px;color:var(--amber-text);margin:3px 0;">Hạn giữ sách: <strong class="num">${formatShortDate(r.holdExpiresAtUtc)}</strong></div>`;
    }
    return renewalCount > 0 ? `<div style="margin:4px 0;">${renewBadge}</div>` : '';
  },

  renderLoanButtons(r) {
    const btns = [];
    if (this.isStaff() && r.status === 'Reserved') {
      btns.push(`<button class="btn btn-primary btn-sm" data-status-id="${esc(r.id)}" data-new-status="Borrowed">Nhận sách</button>`);
    }
    if (this.isStaff() && r.status === 'Borrowed') {
      if (!r.isOverdue && (r.renewalCount ?? 0) < 2) {
        btns.push(`<button class="btn btn-renew btn-sm" data-renew-id="${esc(r.id)}" title="Gia hạn thêm 7 ngày (${r.renewalCount ?? 0}/2)">Gia hạn +7d</button>`);
      }
      btns.push(`<button class="btn btn-outline btn-sm" data-status-id="${esc(r.id)}" data-new-status="Returned">Trả sách</button>`);
    }
    if (r.status === 'Pending' || r.status === 'Reserved') {
      btns.push(`<button class="btn btn-danger-quiet btn-sm" data-cancel-id="${esc(r.id)}">Hủy đặt</button>`);
    }
    return btns.length ? `<div class="loan-actions">${btns.join('')}</div>` : '';
  },

  async renewLoan(id, reopenDrawer = false, extraDays = 7) {
    try {
      const res = await fetch(`${API_BASE}/reservations/${encodeURIComponent(id)}/renew`, {
        method: 'POST',
        headers: authHeaders({ 'Content-Type': 'application/json' }),
        body: JSON.stringify({ extraDays })
      });
      const data = await res.json().catch(() => ({}));
      if (this.handleHttpRejection(res, data)) return;
      if (!res.ok) {
        notify(esc(extractErrorMessage(data, 'Không thể gia hạn phiếu mượn.')), true);
        return;
      }
      const dueStr = data.dueAtUtc ? formatShortDate(data.dueAtUtc) : '—';
      const countStr = `${data.renewalCount ?? 1}/${data.maxRenewals ?? 2}`;
      notify(`Đã gia hạn phiếu <code>#${esc(id.slice(0, 8))}</code> · Hạn trả mới: <strong class="num">${esc(dueStr)}</strong> (GH ${esc(countStr)}).`);
      await this.refreshAll();
      if (state.tracker.id === id) await this.syncTrackedReservation();
      if (reopenDrawer) await this.openReservationDrawer(id);
    } catch {
      notify('Lỗi kết nối tới Library API khi gia hạn phiếu mượn.', true);
    }
  },

  toggleOverduePanel() {
    state.overdueExpanded = !state.overdueExpanded;
    this.renderOverdueBanner();
  },

  async loadOverdueAlerts() {
    const banner = document.getElementById('overdueAlertBanner');
    if (!banner || !this.isStaff()) return;

    try {
      const res = await fetch(`${API_BASE}/reservations/overdue?expiringWithinHours=6`, {
        headers: authHeaders()
      });
      if (!res.ok) {
        const err = await res.json().catch(() => ({}));
        if (this.handleHttpRejection(res, err)) return;
        banner.style.display = 'none';
        return;
      }
      state.overdueReport = await res.json();
      banner.style.display = '';
      this.renderOverdueBanner();
    } catch {
      banner.style.display = 'none';
    }
  },

  renderOverdueBanner() {
    const banner = document.getElementById('overdueAlertBanner');
    if (!banner) return;
    const report = state.overdueReport;
    if (!report) {
      banner.style.display = 'none';
      return;
    }

    const overdueCount = Number(report.overdueCount ?? 0);
    const expiringCount = Number(report.expiringSoonCount ?? 0);
    const overdueList = Array.isArray(report.overdueReservations) ? report.overdueReservations : [];
    const expiringList = Array.isArray(report.expiringSoonHolds) ? report.expiringSoonHolds : [];
    const totalAlerts = overdueCount + expiringCount;
    const updatedText = report.generatedAtUtc ? `Cập nhật ${formatShortDate(report.generatedAtUtc)}` : '';

    if (totalAlerts === 0) {
      state.overdueExpanded = false;
      banner.className = 'overdue-banner is-clean';
      banner.innerHTML = `
        <div class="overdue-banner-bar">
          <div class="overdue-banner-left">
            <div class="overdue-banner-icon" aria-hidden="true">
              <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.1" stroke-linecap="round" stroke-linejoin="round"><path d="M22 11.08V12a10 10 0 1 1-5.93-9.14"/><polyline points="22 4 12 14.01 9 11.01"/></svg>
            </div>
            <div class="overdue-banner-summary">
              <span class="overdue-banner-title">Không có phiếu quá hạn hoặc sắp hết hạn giữ (6 giờ tới)</span>
              ${updatedText ? `<span class="overdue-banner-meta num">${esc(updatedText)}</span>` : ''}
            </div>
          </div>
          <div class="overdue-banner-actions">
            <button type="button" class="btn btn-quiet btn-sm" data-action="refresh-overdue">Kiểm tra lại</button>
          </div>
        </div>
      `;
      return;
    }

    const severityCls = overdueCount > 0 ? 'is-alert' : 'is-warn';
    const pills = [];
    if (overdueCount > 0) {
      pills.push(`<span class="badge badge-Overdue num">${overdueCount} phiếu quá hạn trả</span>`);
    }
    if (expiringCount > 0) {
      pills.push(`<span class="badge badge-Pending num">${expiringCount} phiếu giữ sắp hết hạn (&le;6h)</span>`);
    }

    const groupsHtml = [];
    if (overdueList.length > 0) {
      groupsHtml.push(`
        <div class="overdue-group">
          <div class="overdue-group-head">
            <span>Quá hạn trả sách</span>
            <span class="badge badge-Overdue num">${overdueList.length}</span>
          </div>
          <div class="overdue-item-list">
            ${overdueList.map(item => `
              <button type="button" class="overdue-item" data-drawer-order="${esc(item.id)}" title="Nhấp để mở chi tiết phiếu #${esc(item.id.slice(0, 8))}">
                <div class="overdue-item-main">
                  <div class="overdue-item-title">${esc(item.bookTitle || 'Sách thư viện')}</div>
                  <div class="overdue-item-sub">${esc(item.userName || 'Bạn đọc')} · Hạn trả <span class="num">${formatShortDate(item.dueAtUtc)}</span></div>
                </div>
                <div class="overdue-item-right">
                  ${(item.renewalCount ?? 0) > 0 ? `<span class="badge badge-Renewed num">GH ${item.renewalCount}/2</span>` : ''}
                  <span class="badge badge-Overdue num">Quá ${esc(formatDurationHours(item.hoursOverdue))}</span>
                </div>
              </button>
            `).join('')}
          </div>
        </div>
      `);
    }

    if (expiringList.length > 0) {
      groupsHtml.push(`
        <div class="overdue-group">
          <div class="overdue-group-head">
            <span>Phiếu giữ sắp hết hạn (&le;6 giờ)</span>
            <span class="badge badge-Pending num">${expiringList.length}</span>
          </div>
          <div class="overdue-item-list">
            ${expiringList.map(item => `
              <button type="button" class="overdue-item" data-drawer-order="${esc(item.id)}" title="Nhấp để mở chi tiết phiếu #${esc(item.id.slice(0, 8))}">
                <div class="overdue-item-main">
                  <div class="overdue-item-title">${esc(item.bookTitle || 'Sách thư viện')}</div>
                  <div class="overdue-item-sub">${esc(item.userName || 'Bạn đọc')} · Hạn giữ <span class="num">${formatShortDate(item.holdExpiresAtUtc)}</span></div>
                </div>
                <div class="overdue-item-right">
                  <span class="badge badge-Pending num">Còn ${esc(formatDurationHours(item.hoursRemaining))}</span>
                </div>
              </button>
            `).join('')}
          </div>
        </div>
      `);
    }

    banner.className = `overdue-banner ${severityCls}`;
    banner.innerHTML = `
      <div class="overdue-banner-bar">
        <div class="overdue-banner-left">
          <div class="overdue-banner-icon" aria-hidden="true">
            <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.1" stroke-linecap="round" stroke-linejoin="round"><path d="M10.29 3.86L1.82 18a2 2 0 0 0 1.71 3h16.94a2 2 0 0 0 1.71-3L13.71 3.86a2 2 0 0 0-3.42 0z"/><line x1="12" y1="9" x2="12" y2="13"/><line x1="12" y1="17" x2="12.01" y2="17"/></svg>
          </div>
          <div class="overdue-banner-summary">
            <span class="overdue-banner-title">Cảnh báo hạn mượn &amp; giữ sách:</span>
            ${pills.join('')}
            ${updatedText ? `<span class="overdue-banner-meta num">${esc(updatedText)}</span>` : ''}
          </div>
        </div>
        <div class="overdue-banner-actions">
          <button type="button" class="btn btn-outline btn-sm" data-action="toggle-overdue-panel">
            ${state.overdueExpanded ? 'Thu gọn' : `Xem nhanh (${totalAlerts})`}
          </button>
        </div>
      </div>
      ${state.overdueExpanded && groupsHtml.length > 0 ? `<div class="overdue-panel"><div class="overdue-panel-grid">${groupsHtml.join('')}</div></div>` : ''}
    `;
  },

  async changeStatus(id, newStatus, reopenDrawer = false) {
    try {
      const res = await fetch(`${API_BASE}/reservations/${id}/status`, {
        method: 'PUT',
        headers: authHeaders({ 'Content-Type': 'application/json' }),
        body: JSON.stringify({ newStatus })
      });
      const data = await res.json().catch(() => ({}));
      if (this.handleHttpRejection(res, data, 'Cập nhật giao/trả sách yêu cầu đăng nhập tài khoản Thủ thư.')) return;
      if (!res.ok) {
        notify(esc(extractErrorMessage(data, 'Không thể cập nhật trạng thái phiếu.')), true);
        return;
      }
      notify(`Đã cập nhật trạng thái sang <strong>${esc(statusText(data.status))}</strong>.`);
      await this.refreshAll();
      if (state.tracker.id === id) await this.syncTrackedReservation();
      if (reopenDrawer) await this.openReservationDrawer(id);
    } catch {
      notify('Lỗi kết nối tới Library API khi cập nhật trạng thái.', true);
    }
  },

  async cancelOrder(id, reopenDrawer = false) {
    try {
      const res = await fetch(`${API_BASE}/reservations/${id}/cancel`, {
        method: 'POST',
        headers: activeAuthHeaders({ 'Content-Type': 'application/json' }),
        body: JSON.stringify({ reason: 'Hủy phiếu từ giao diện Web.' })
      });
      const data = await res.json().catch(() => ({}));
      if (res.status === 429 && this.handleHttpRejection(res, data)) return;
      if (!res.ok) {
        notify(esc(extractErrorMessage(data, 'Không thể hủy phiếu.')), true);
        return;
      }
      notify('Đã hủy phiếu đặt sách và hoàn lại bản khả dụng (nếu đã giữ chỗ).');
      await this.refreshAll();
      if (state.tracker.id === id) await this.syncTrackedReservation();
      if (reopenDrawer) await this.openReservationDrawer(id);
    } catch {
      notify('Lỗi kết nối tới Library API khi hủy phiếu.', true);
    }
  },

  async republishSingle(id) {
    try {
      const res = await fetch(`${API_BASE}/diagnostics/republish/${id}`, {
        method: 'POST',
        headers: authHeaders()
      });
      const data = await res.json().catch(() => ({}));
      if (this.handleHttpRejection(res, data, 'Đẩy lại bản tin vào hàng đợi yêu cầu quyền Thủ thư.')) return;
      if (!res.ok) {
        notify(esc(extractErrorMessage(data, 'Không thể phát lặp lại bản tin.')), true);
        return;
      }
      notify(`Đã phát lại phiếu <code>#${esc(id.slice(0, 8))}</code> vào RabbitMQ.`);
      setTimeout(() => this.refreshActiveViews(), 900);
    } catch {
      notify('Lỗi kết nối tới API khi phát lặp lại bản tin.', true);
    }
  },

  async loadAllOrders() {
    const tbody = document.getElementById('manageTableBody');
    if (!tbody || !this.isStaff()) return;
    try {
      const kw = document.getElementById('manageSearch')?.value.trim() || '';
      const params = new URLSearchParams();
      if (state.manageStatus) params.set('status', state.manageStatus);
      if (kw) params.set('search', kw);

      const qs = params.toString();
      const res = await fetch(`${API_BASE}/reservations${qs ? `?${qs}` : ''}`, { headers: authHeaders() });
      if (!res.ok) {
        const err = await res.json().catch(() => ({}));
        if (this.handleHttpRejection(res, err, 'Xem danh sách toàn bộ phiếu đặt mượn yêu cầu quyền Thủ thư.')) {
          return;
        }
        throw new Error(extractErrorMessage(err, 'Không tải được danh sách phiếu đặt mượn.'));
      }
      const rows = await res.json();
      this.mergeRecentOrders(rows);

      if (rows.length === 0) {
        tbody.innerHTML = '<tr><td colspan="7" class="empty-box">Không có phiếu đặt mượn nào phù hợp.</td></tr>';
        return;
      }

      tbody.innerHTML = rows.map(r => {
        const renewalCount = r.renewalCount ?? 0;
        const renewBadge = renewalCount > 0
          ? `<span class="badge badge-Renewed num" title="Đã gia hạn ${renewalCount}/2 lần">GH ${renewalCount}/2</span>`
          : '';
        let deadlineCell = '<span style="color:var(--text-muted);">—</span>';
        if (r.isOverdue) {
          deadlineCell = `<div class="deadline-cell"><span class="badge badge-Overdue">Quá hạn · ${formatShortDate(r.dueAtUtc)}</span>${renewBadge}</div>`;
        } else if (r.status === 'Borrowed' && r.dueAtUtc) {
          deadlineCell = `<div class="deadline-cell"><span class="num">Trả: ${formatShortDate(r.dueAtUtc)}</span>${renewBadge}</div>`;
        } else if (r.status === 'Reserved' && r.holdExpiresAtUtc) {
          deadlineCell = `<span class="num">Giữ: ${formatShortDate(r.holdExpiresAtUtc)}</span>`;
        } else if (renewBadge) {
          deadlineCell = `<div class="deadline-cell">${renewBadge}</div>`;
        }

        const actBtns = [];
        if (r.status === 'Reserved') {
          actBtns.push(`<button class="btn btn-primary btn-sm" data-status-id="${esc(r.id)}" data-new-status="Borrowed">Giao sách</button>`);
        }
        if (r.status === 'Borrowed') {
          if (!r.isOverdue && renewalCount < 2) {
            actBtns.push(`<button class="btn btn-renew btn-sm" data-renew-id="${esc(r.id)}" title="Gia hạn thêm 7 ngày (${renewalCount}/2)">Gia hạn +7d</button>`);
          }
          actBtns.push(`<button class="btn btn-outline btn-sm" data-status-id="${esc(r.id)}" data-new-status="Returned">Nhận trả</button>`);
        }
        if (r.status === 'Pending' || r.status === 'Reserved') {
          actBtns.push(`<button class="btn btn-danger-quiet btn-sm" data-cancel-id="${esc(r.id)}">Hủy</button>`);
        }

        return `
          <tr class="clickable" data-row-order="${esc(r.id)}">
            <td>
              <button class="text-action mono" data-drawer-order="${esc(r.id)}">#${esc(r.id.slice(0, 8))}</button>
              <div class="mono trace-copy" title="${esc(r.correlationId ? `Nhấp để sao chép: ${r.correlationId}` : 'Không có Correlation ID')}" data-copy-value="${esc(r.correlationId || '')}" data-copy-label="Correlation ID">
                ${esc(r.correlationId ? (r.correlationId.length > 16 ? r.correlationId.slice(0, 16) + '…' : r.correlationId) : '—')}
              </div>
            </td>
            <td class="col-reader">
              <div style="font-weight:500;">${esc(r.userName)}</div>
              <div style="font-size:11.5px;color:var(--text-muted);">${esc(r.userPhone || '')}</div>
            </td>
            <td style="font-weight:500;">${esc(r.bookTitle)}</td>
            <td><span class="badge badge-${esc(r.status)}">${esc(r.status)}</span></td>
            <td>${deadlineCell}</td>
            <td class="num" style="color:var(--text-muted);white-space:nowrap;">${formatShortDate(r.createdAt)}</td>
            <td style="text-align:right;white-space:nowrap;">
              <div class="table-actions">${actBtns.join('')}</div>
            </td>
          </tr>
        `;
      }).join('');
    } catch (err) {
      tbody.innerHTML = `<tr><td colspan="7" class="empty-box" style="color:var(--rose-text);">${esc(err.message || 'Không tải được dữ liệu mượn trả.')}</td></tr>`;
    }
  },

  async openReservationDrawer(id) {
    try {
      const res = await fetch(`${API_BASE}/reservations/${encodeURIComponent(id)}`, { headers: requestHeaders() });
      const d = await res.json().catch(() => ({}));
      if (!res.ok) {
        notify(esc(extractErrorMessage(d, 'Không tải được chi tiết phiếu đặt mượn.')), true);
        return;
      }

      setText('detailSheetTitle', `Chi tiết phiếu #${d.id.slice(0, 8)}`);
      const rejected = d.status === 'Rejected';

      const renewalCount = d.renewalCount ?? 0;
      const policyBadges = [];
      if (d.isOverdue) {
        policyBadges.push(`<span class="badge badge-Overdue">Quá hạn trả (${formatTime(d.dueAtUtc)})</span>`);
      } else if (d.dueAtUtc) {
        policyBadges.push(`<span class="badge badge-Borrowed">Hạn trả: ${formatShortDate(d.dueAtUtc)}</span>`);
      }
      if (renewalCount > 0) {
        policyBadges.push(`<span class="badge badge-Renewed num">Đã gia hạn ${renewalCount}/2</span>`);
      }
      if (d.holdExpiresAtUtc && d.status === 'Reserved') {
        policyBadges.push(`<span class="badge badge-Pending">Hạn giữ sách: ${formatShortDate(d.holdExpiresAtUtc)}</span>`);
      }

      const actions = [];
      if (this.isStaff() && d.status === 'Reserved') {
        actions.push(`<button class="btn btn-primary btn-sm" data-drawer-status-id="${esc(d.id)}" data-new-status="Borrowed">Giao sách (Borrowed)</button>`);
      }
      if (this.isStaff() && d.status === 'Borrowed') {
        if (!d.isOverdue && renewalCount < 2) {
          actions.push(`<button class="btn btn-renew btn-sm" data-drawer-renew-id="${esc(d.id)}">Gia hạn +7 ngày (${renewalCount}/2)</button>`);
        }
        actions.push(`<button class="btn btn-outline btn-sm" data-drawer-status-id="${esc(d.id)}" data-new-status="Returned">Xác nhận trả (Returned)</button>`);
      }
      if (d.status === 'Pending' || d.status === 'Reserved') {
        actions.push(`<button class="btn btn-danger-quiet btn-sm" data-drawer-cancel-id="${esc(d.id)}">Hủy phiếu</button>`);
      }
      if (this.isStaff()) {
        actions.push(`<button class="btn btn-outline btn-sm" data-republish-id="${esc(d.id)}">Đẩy lại hàng đợi</button>`);
      }

      const trailHtml = (d.auditTrail && d.auditTrail.length > 0)
        ? d.auditTrail.map(a => `
            <div style="padding:8px 12px;border-bottom:1px solid var(--border);font-size:12px;">
              <div style="display:flex;justify-content:space-between;gap:8px;margin-bottom:2px;">
                <div>
                  <span class="service-tag ${a.serviceName === 'Library.Worker' ? 'worker' : ''}">${esc(a.serviceName)}</span>
                  <strong class="mono" style="margin-left:6px;">${esc(a.eventType)}</strong>
                </div>
                <span class="num" style="color:var(--text-muted);font-size:11px;">${formatShortDate(a.createdAt)}</span>
              </div>
              <div style="color:var(--text-secondary);">${esc(a.message)}</div>
            </div>
          `).join('')
        : '<div class="empty-box" style="padding:14px;">Chưa có bản ghi nhật ký cho phiếu này.</div>';

      const body = document.getElementById('detailSheetBody');
      if (body) {
        body.innerHTML = `
          <div style="display:flex;justify-content:space-between;align-items:flex-start;gap:10px;padding-bottom:12px;border-bottom:1px solid var(--border);">
            <div>
              <h4 style="margin:0;font-size:15.5px;font-weight:700;">${esc(d.bookTitle)}</h4>
              <div style="font-size:12.5px;color:var(--text-muted);margin-top:2px;">
                Bạn đọc: <strong>${esc(d.userName)}</strong> (${esc(d.userEmail || '—')})
              </div>
            </div>
            <span class="badge badge-${esc(d.status)}">${esc(d.status)}</span>
          </div>

          ${policyBadges.length ? `<div style="display:flex;flex-wrap:wrap;gap:6px;margin-top:10px;">${policyBadges.join('')}</div>` : ''}

          <div style="margin-top:12px;display:flex;flex-wrap:wrap;gap:6px;">
            <button class="chip chip-compact" title="${esc(d.id)}" data-copy-value="${esc(d.id)}" data-copy-label="Mã phiếu">ID: ${esc(d.id.slice(0, 12))}…</button>
            ${d.correlationId ? `<button class="chip chip-compact" title="${esc(d.correlationId)}" data-copy-value="${esc(d.correlationId)}" data-copy-label="Correlation ID">Trace: ${esc(d.correlationId)}</button>` : ''}
            ${d.idempotencyKey ? `<button class="chip chip-compact" title="${esc(d.idempotencyKey)}" data-copy-value="${esc(d.idempotencyKey)}" data-copy-label="Idempotency-Key">Idem: ${esc(d.idempotencyKey)}</button>` : ''}
          </div>

          <div style="margin-top:12px;padding:12px 14px;border-radius:16px;background:var(--bg-subtle);border:1px solid var(--border);font-size:12.5px;">
            <strong>Ghi chú xử lý:</strong> ${esc(d.reasonMessage || 'Đang chờ Worker xử lý...')}
          </div>

          <div class="steps-row num" style="grid-template-columns:repeat(2,1fr);">
            <div class="step-box completed">
              <div class="step-label">1 · Library.API</div>
              <div class="step-name">Tiếp nhận (Pending)</div>
              <div class="step-ts">${formatShortDate(d.createdAt)}</div>
            </div>
            <div class="step-box ${rejected ? 'failed' : (d.processedAt ? 'completed' : '')}">
              <div class="step-label">2 · Library.Worker</div>
              <div class="step-name">${rejected ? 'Từ chối / Hủy' : 'Giữ sách (Reserved)'}</div>
              <div class="step-ts">${formatShortDate(d.processedAt)}</div>
            </div>
            <div class="step-box ${d.borrowedAt ? 'completed' : ''}">
              <div class="step-label">3 · Thủ thư</div>
              <div class="step-name">Giao sách (Borrowed)</div>
              <div class="step-ts">${formatShortDate(d.borrowedAt)}</div>
            </div>
            <div class="step-box ${d.returnedAt ? 'completed' : ''}">
              <div class="step-label">4 · Hoàn tất</div>
              <div class="step-name">Trả sách (Returned)</div>
              <div class="step-ts">${formatShortDate(d.returnedAt)}</div>
            </div>
          </div>

          <div style="display:flex;flex-wrap:wrap;gap:8px;margin-top:14px;">
            ${actions.join('')}
          </div>

          <div style="margin-top:18px;">
            <div style="font-size:12.5px;font-weight:700;margin-bottom:8px;">Nhật ký xử lý riêng phiếu</div>
            <div style="border:1px solid var(--border);border-radius:16px;overflow:hidden;background:var(--bg-subtle);">
              ${trailHtml}
            </div>
          </div>

          <details style="margin-top:14px;">
            <summary style="cursor:pointer;font-size:12px;color:var(--text-secondary);font-weight:500;">Xem dữ liệu JSON gốc</summary>
            <pre class="json-box mono">${esc(JSON.stringify(d, null, 2))}</pre>
          </details>
        `;
      }

      this.openSheet('detailSheet');
    } catch {
      notify('Không thể kết nối tới API để xem chi tiết phiếu.', true);
    }
  },

  async loadAuditLogs() {
    const tbody = document.getElementById('auditTableBody');
    if (!tbody || !this.isStaff()) return;
    try {
      const kw = document.getElementById('auditSearch')?.value.trim() || '';
      const params = new URLSearchParams({ limit: '60' });
      if (state.auditService) params.set('service', state.auditService);
      if (kw) params.set('search', kw);

      const res = await fetch(`${API_BASE}/audit-logs?${params.toString()}`, { headers: authHeaders() });
      if (!res.ok) {
        const err = await res.json().catch(() => ({}));
        if (this.handleHttpRejection(res, err, 'Xem nhật ký xử lý hệ thống yêu cầu quyền Thủ thư.')) {
          return;
        }
        throw new Error(extractErrorMessage(err, 'Không tải được nhật ký xử lý.'));
      }
      const logs = await res.json();

      if (logs.length === 0) {
        tbody.innerHTML = '<tr><td colspan="5" class="empty-box">Chưa có bản ghi nhật ký phù hợp.</td></tr>';
        return;
      }

      tbody.innerHTML = logs.map(l => `
        <tr>
          <td class="num" style="white-space:nowrap;color:var(--text-muted);">${formatTime(l.createdAt)}</td>
          <td><span class="service-tag ${l.serviceName === 'Library.Worker' ? 'worker' : ''}">${esc(l.serviceName)}</span></td>
          <td class="mono" style="font-weight:600;white-space:nowrap;">${esc(l.eventType)}</td>
          <td class="mono" style="white-space:nowrap;">
            ${l.correlationId
              ? `<button class="text-action mono" title="${esc(l.correlationId)}" data-copy-value="${esc(l.correlationId)}" data-copy-label="Correlation ID">${esc(l.correlationId.length > 16 ? l.correlationId.slice(0, 16) + '…' : l.correlationId)}</button>`
              : '—'}
          </td>
          <td style="min-width:260px;">
            ${esc(l.message)}
            ${l.reservationId ? `<button class="text-action mono" style="margin-left:6px;" data-drawer-order="${esc(l.reservationId)}">Xem phiếu</button>` : ''}
          </td>
        </tr>
      `).join('');
    } catch (err) {
      tbody.innerHTML = `<tr><td colspan="5" class="empty-box" style="color:var(--rose-text);">${esc(err.message || 'Không tải được nhật ký xử lý.')}</td></tr>`;
    }
  },

  async exportCsv(kind) {
    try {
      let url;
      let defaultName;
      if (kind === 'reservations') {
        const params = new URLSearchParams();
        const kw = document.getElementById('manageSearch')?.value.trim();
        if (state.manageStatus) params.set('status', state.manageStatus);
        if (kw) params.set('search', kw);
        const qs = params.toString();
        url = `${API_BASE}/reservations/export.csv${qs ? `?${qs}` : ''}`;
        defaultName = 'library-reservations.csv';
      } else {
        const params = new URLSearchParams({ take: '1000' });
        const kw = document.getElementById('auditSearch')?.value.trim();
        if (state.auditService) params.set('service', state.auditService);
        if (kw) params.set('search', kw);
        url = `${API_BASE}/audit-logs/export.csv?${params.toString()}`;
        defaultName = 'library-audit-logs.csv';
      }

      const res = await fetch(url, { headers: authHeaders() });
      if (!res.ok) {
        const err = await res.json().catch(() => ({}));
        if (this.handleHttpRejection(res, err, 'Xuất Excel (.csv) yêu cầu đăng nhập tài khoản Thủ thư.')) return;
        notify(esc(extractErrorMessage(err, `Xuất CSV thất bại (HTTP ${res.status}).`)), true);
        return;
      }

      const blob = await res.blob();
      const filename = extractFilename(res.headers.get('Content-Disposition'), defaultName);
      const blobUrl = URL.createObjectURL(blob);
      const a = document.createElement('a');
      a.href = blobUrl;
      a.download = filename;
      document.body.appendChild(a);
      a.click();
      a.remove();
      setTimeout(() => URL.revokeObjectURL(blobUrl), 1000);

      notify(`Đã tải file Excel (.csv): <code>${esc(filename)}</code>`);
    } catch {
      notify('Lỗi kết nối tới Library API khi xuất CSV.', true);
    }
  },

  setLabOutput(html) {
    const out = document.getElementById('labOutput');
    if (out) out.innerHTML = html;
  },

  async runLabBurst() {
    try {
      const res = await fetch(`${API_BASE}/books`, { headers: requestHeaders() });
      const allBooks = res.ok ? await res.json() : state.books;
      if (!allBooks || allBooks.length === 0) {
        notify('Chưa có đầu sách nào để chạy kiểm thử.', true);
        return;
      }
      const avail = allBooks.filter(b => b.availableCopies > 0).sort((a, b) => a.availableCopies - b.availableCopies);
      const target = avail.find(b => b.availableCopies === 1) || avail[0] || allBooks[0];

      const results = await this.reserveBurst(target.id, 5, `${target.title} (${target.availableCopies}/${target.totalCopies} bản)`);
      const okCount = (results || []).filter(r => r.ok).length;
      this.setLabOutput(`
        <strong>Kịch bản 1 — Tranh chấp tồn kho (5 request đồng thời):</strong> Đã gửi vào <em>${esc(target.title)}</em> (trước khi chạy: <strong>${target.availableCopies}/${target.totalCopies}</strong> bản).<br>
        API tiếp nhận: <strong>${okCount}/5</strong> (<code>202 Accepted</code>). Mở mục <button class="text-action" data-nav="manage">Phiếu đặt mượn</button> để kiểm tra Worker duyệt đúng số bản khả dụng và từ chối phần dư.
      `);
      setTimeout(() => this.refreshActiveViews(), 1300);
    } catch {
      notify('Không thể kết nối tới API để chạy kiểm thử tranh chấp.', true);
    }
  },

  async runLabIdempotencyKey() {
    const userId = this.getActiveReaderId();
    if (!userId) {
      notify('Vui lòng chọn bạn đọc trước khi kiểm thử.', true);
      return;
    }

    try {
      const booksRes = await fetch(`${API_BASE}/books`, { headers: requestHeaders() });
      const allBooks = booksRes.ok ? await booksRes.json() : state.books;
      const target = (allBooks || []).find(b => b.availableCopies > 0) || (allBooks || [])[0];
      if (!target) {
        notify('Chưa có đầu sách nào để kiểm thử Idempotency-Key.', true);
        return;
      }

      const sharedKey = newTokenId('idem-test');
      const payload = JSON.stringify({ bookId: target.id, userId });

      const r1 = await fetch(`${API_BASE}/reservations`, {
        method: 'POST',
        headers: requestHeaders({ 'Content-Type': 'application/json', 'Idempotency-Key': sharedKey }),
        body: payload
      });
      const d1 = await r1.json().catch(() => ({}));
      if (this.handleHttpRejection(r1, d1)) return;
      if (!r1.ok) {
        notify(esc(extractErrorMessage(d1, 'Yêu cầu lần 1 thất bại.')), true);
        return;
      }

      const r2 = await fetch(`${API_BASE}/reservations`, {
        method: 'POST',
        headers: requestHeaders({ 'Content-Type': 'application/json', 'Idempotency-Key': sharedKey }),
        body: payload
      });
      const d2 = await r2.json().catch(() => ({}));
      if (this.handleHttpRejection(r2, d2)) return;

      const replayHeader = r2.headers.get('Idempotency-Replayed') || String(d2.idempotencyReplayed ?? false);
      const sameId = d1.id && d1.id === d2.id;

      this.setLabOutput(`
        <div style="font-weight:700;margin-bottom:8px;">Kịch bản 2 — Chặn gửi trùng với khóa <code>${esc(sharedKey)}</code></div>
        <div style="display:grid;grid-template-columns:repeat(auto-fit,minmax(240px,1fr));gap:12px;">
          <div style="padding:12px 15px;border-radius:16px;border:1px solid var(--border);background:var(--bg-surface);">
            <div><strong>Lần gửi 1 (Tạo mới):</strong> HTTP <code>${r1.status}</code></div>
            <div class="mono" style="margin-top:4px;">ID: ${esc(d1.id || '—')}</div>
            <div>idempotencyReplayed: <code>${esc(String(d1.idempotencyReplayed ?? false))}</code></div>
          </div>
          <div style="padding:12px 15px;border-radius:16px;border:1px solid var(--emerald);background:var(--emerald-soft);">
            <div><strong>Lần gửi 2 (Gửi trùng):</strong> HTTP <code>${r2.status}</code></div>
            <div class="mono" style="margin-top:4px;">ID: ${esc(d2.id || '—')}</div>
            <div>Header <code>Idempotency-Replayed</code>: <strong>${esc(replayHeader)}</strong></div>
          </div>
        </div>
        <div style="margin-top:9px;display:flex;flex-wrap:wrap;align-items:center;justify-content:space-between;gap:8px;">
          <span style="color:${sameId ? 'var(--emerald-text)' : 'var(--rose-text)'};font-weight:600;">
            ${sameId ? 'Kết quả đạt: Trả về cùng 1 mã phiếu, không tạo bản ghi trùng trong CSDL.' : 'Cảnh báo: Hai lần gửi trả về mã phiếu khác nhau.'}
          </span>
          ${d1.id ? `<button class="btn btn-outline btn-sm" data-drawer-order="${esc(d1.id)}">Xem chi tiết phiếu</button>` : ''}
        </div>
      `);

      notify(`Kiểm thử Idempotency-Key xong: Lần 1 <code>${r1.status}</code> → Lần 2 <code>${r2.status}</code> (Replayed: <strong>${esc(replayHeader)}</strong>).`);
      await this.loadTelemetry();
    } catch {
      notify('Lỗi kết nối tới API khi chạy kiểm thử Idempotency-Key.', true);
    }
  },

  async runLabIdempotentConsumer() {
    try {
      const listRes = await fetch(`${API_BASE}/reservations`, { headers: authHeaders() });
      if (!listRes.ok) {
        const err = await listRes.json().catch(() => ({}));
        if (this.handleHttpRejection(listRes, err, 'Phát lặp bản tin yêu cầu đăng nhập quyền Thủ thư.')) return;
        notify('Không lấy được danh sách phiếu để chạy kiểm thử.', true);
        return;
      }
      const resList = await listRes.json().catch(() => []);
      const processed = resList.find(r => r.status !== 'Pending');
      if (!processed) {
        notify('Hãy đặt ít nhất 1 cuốn sách trước để có phiếu đã duyệt dùng kiểm thử.', true);
        return;
      }

      const res = await fetch(`${API_BASE}/diagnostics/republish/${processed.id}`, {
        method: 'POST',
        headers: authHeaders()
      });
      const data = await res.json().catch(() => ({}));
      if (this.handleHttpRejection(res, data, 'Phát lặp bản tin yêu cầu đăng nhập quyền Thủ thư.')) return;
      if (!res.ok) {
        notify(esc(extractErrorMessage(data, 'Không thể phát lặp lại bản tin.')), true);
        return;
      }

      this.setLabOutput(`
        <strong>Kịch bản 3 — Idempotent Consumer:</strong> Đã phát lặp lại bản tin phiếu <button class="text-action mono" data-drawer-order="${esc(processed.id)}">#${esc(processed.id.slice(0, 8))}</button> (Trace <code>${esc(data.correlationId || '—')}</code>).<br>
        Worker kiểm tra trạng thái hiện tại (<code>${esc(processed.status)}</code>) và ghi <code>IdempotentSkipped</code> mà không trừ tồn kho lần hai.
      `);
      notify(`Đã phát lặp phiếu <code>#${esc(processed.id.slice(0, 8))}</code> vào RabbitMQ.`);
      setTimeout(() => this.refreshActiveViews(), 1100);
    } catch {
      notify('Lỗi kết nối tới API khi chạy kiểm thử xử lý lặp tin nhắn.', true);
    }
  },

  async runLabPoison() {
    try {
      const res = await fetch(`${API_BASE}/diagnostics/poison-message`, {
        method: 'POST',
        headers: authHeaders()
      });
      const data = await res.json().catch(() => ({}));
      if (this.handleHttpRejection(res, data, 'Giả lập lỗi vào DLQ yêu cầu đăng nhập quyền Thủ thư.')) return;
      if (!res.ok) {
        notify(esc(extractErrorMessage(data, 'Không gửi được gói tin lỗi.')), true);
        return;
      }

      this.setLabOutput(`
        <strong>Kịch bản 4 — Dead Letter Queue:</strong> Đã gửi gói tin JSON hỏng định dạng (Trace <code>${esc(data.correlationId || '—')}</code>).<br>
        Worker gọi <code>BasicReject(requeue: false)</code> và chuyển vào <code>${esc(data.deadLetterQueue || 'library.reservations.dlq')}</code>.
      `);
      notify(`Đã gửi gói tin lỗi vào Exchange (Trace <code>${esc(data.correlationId || '—')}</code>).`);
      setTimeout(() => this.refreshActiveViews(), 1100);
    } catch {
      notify('Lỗi kết nối tới API khi gửi gói tin lỗi vào DLQ.', true);
    }
  },

  async runLabReplayDlq() {
    try {
      const res = await fetch(`${API_BASE}/diagnostics/replay-dlq?maxCount=10`, {
        method: 'POST',
        headers: authHeaders({ 'Content-Type': 'application/json' }),
        body: JSON.stringify({ maxCount: 10 })
      });
      const data = await res.json().catch(() => ({}));
      if (this.handleHttpRejection(res, data, 'Phát lại DLQ yêu cầu đăng nhập quyền Thủ thư.')) return;
      if (!res.ok) {
        notify(esc(extractErrorMessage(data, 'Không thể phát lại gói tin từ Dead Letter Queue.')), true);
        return;
      }

      this.setLabOutput(`
        <strong>Kịch bản 5 — Phát lại DLQ:</strong> ${esc(data.message || `Đã phát lại ${data.replayedCount ?? 0} bản tin.`)}<br>
        Đã phát lại: <strong>${data.replayedCount ?? 0}</strong> · Còn lại trong DLQ: <strong>${data.remainingDeadLetterMessages ?? 0}</strong> · Trace: <code>${esc(data.correlationId || '—')}</code>
      `);
      notify(esc(data.message || `Đã phát lại ${data.replayedCount ?? 0} bản tin từ DLQ.`));
      setTimeout(() => this.refreshActiveViews(), 1100);
    } catch {
      notify('Lỗi kết nối tới API khi thực thi phát lại DLQ.', true);
    }
  },

  async runLabHealthCheck() {
    const t0 = performance.now();
    try {
      const [healthRes, queuesRes, metricsRes] = await Promise.all([
        fetch(`${API_BASE}/health`, { headers: requestHeaders() }),
        fetch(`${API_BASE}/queues`, { headers: requestHeaders() }),
        fetch(`${API_BASE}/metrics/summary`, { headers: requestHeaders() })
      ]);
      const elapsed = (performance.now() - t0).toFixed(1);
      const h = await healthRes.json().catch(() => ({}));
      const q = await queuesRes.json().catch(() => ({}));
      const m = await metricsRes.json().catch(() => ({}));

      this.setLabOutput(`
        <strong>Kịch bản 6 — Kiểm tra sức khỏe &amp; hiệu năng toàn hệ thống (${elapsed} ms):</strong><br>
        • Trạng thái tổng: <strong>${esc(h.status || `HTTP ${healthRes.status}`)}</strong> · CSDL (${esc(h.databaseProvider || 'PostgreSQL')}): <strong>${esc(h.database || '—')}</strong> · RabbitMQ: <strong>${esc(h.rabbitmq || '—')}</strong><br>
        • Hàng đợi chính: <strong>${q.mainQueueMessages ?? 0}</strong> chờ (<strong>${q.mainQueueConsumers ?? 0}</strong> consumers) · DLQ: <strong>${q.deadLetterMessages ?? 0}</strong> · Outbox chờ: <strong>${q.outbox?.pending ?? 0}</strong><br>
        • API Latency TB: <strong>${Number(m.averageLatencyMs ?? 0).toFixed(1)} ms</strong> · P95: <strong>${Number(m.p95LatencyMs ?? 0).toFixed(1)} ms</strong> · Tổng request: <strong>${m.totalRequests ?? 0}</strong> (lỗi 5xx: <strong>${m.errorRequests ?? 0}</strong>)
      `);
      notify(`Kiểm tra hệ thống hoàn tất trong <strong>${elapsed} ms</strong> — trạng thái: <strong>${esc(h.status || 'OK')}</strong>.`);
      await this.loadTelemetry();
    } catch {
      notify('Không thể kết nối tới API để chạy kiểm tra sức khỏe.', true);
    }
  },

  inspectOrder(id) {
    const inp = document.getElementById('lookupInput');
    if (inp) inp.value = id;
    this.switchView('lookup');
    this.lookupOrder();
  },

  async lookupOrder(ev) {
    if (ev && typeof ev.preventDefault === 'function') ev.preventDefault();
    const id = document.getElementById('lookupInput')?.value.trim() || '';
    const out = document.getElementById('lookupResult');
    if (!out) return;
    if (!id) {
      notify('Vui lòng nhập mã GUID của phiếu cần tra cứu.', true);
      return;
    }
    if (!GUID_REGEX.test(id)) {
      out.innerHTML = '<div class="empty-box" style="color:var(--rose-text);border:1px solid var(--rose);border-radius:18px;background:var(--rose-soft);">Định dạng mã phiếu không phải GUID hợp lệ.</div>';
      return;
    }

    this.startTopLoader();
    out.innerHTML = '<div class="skel-list" style="border:1px solid var(--border);border-radius:18px;background:var(--bg-subtle);"><div class="skel skel-title"></div><div class="skel skel-line"></div><div class="skel skel-line short"></div></div>';

    try {
      const res = await fetch(`${API_BASE}/reservations/${encodeURIComponent(id)}`, { headers: requestHeaders() });
      if (!res.ok) {
        const err = await res.json().catch(() => ({}));
        const msg = res.status === 404
          ? extractErrorMessage(err, 'Không tìm thấy phiếu đặt mượn với mã GUID đã nhập.')
          : extractErrorMessage(err, `Không thể tra cứu phiếu (HTTP ${res.status}).`);
        out.innerHTML = `<div class="empty-box" style="color:var(--rose-text);border:1px solid var(--rose);border-radius:18px;background:var(--rose-soft);">${esc(msg)}</div>`;
        return;
      }

      const d = await res.json();
      const rejected = d.status === 'Rejected';
      const trailHtml = (d.auditTrail && d.auditTrail.length > 0)
        ? `
          <div style="margin-top:16px;">
            <div style="font-size:13px;font-weight:700;margin-bottom:8px;">Nhật ký xử lý xuyên dịch vụ</div>
            <div style="border:1px solid var(--border);border-radius:16px;overflow:hidden;background:var(--bg-surface);">
              ${d.auditTrail.map(a => `
                <div style="padding:10px 14px;border-bottom:1px solid var(--border);display:flex;flex-wrap:wrap;justify-content:space-between;gap:8px;font-size:12.5px;">
                  <div>
                    <span class="service-tag ${a.serviceName === 'Library.Worker' ? 'worker' : ''}">${esc(a.serviceName)}</span>
                    <strong class="mono" style="margin:0 6px;">${esc(a.eventType)}</strong>
                    <span>${esc(a.message)}</span>
                  </div>
                  <span class="num" style="color:var(--text-muted);font-size:11.5px;">${formatTime(a.createdAt)}</span>
                </div>
              `).join('')}
            </div>
          </div>
        `
        : '';

      out.innerHTML = `
        <div style="border:1px solid var(--border);border-radius:20px;padding:22px;background:var(--bg-subtle);">
          <div style="display:flex;flex-wrap:wrap;justify-content:space-between;align-items:flex-start;gap:12px;padding-bottom:14px;border-bottom:1px solid var(--border);">
            <div>
              <h3 style="margin:0;font-size:16px;font-weight:700;">${esc(d.bookTitle)}</h3>
              <div style="font-size:12.5px;color:var(--text-muted);margin-top:3px;">
                Bạn đọc: <strong>${esc(d.userName)}</strong> (${esc(d.userEmail || '—')})
              </div>
            </div>
            <div style="display:flex;gap:6px;flex-wrap:wrap;align-items:center;">
              ${d.isOverdue ? '<span class="badge badge-Overdue">Quá hạn trả</span>' : ''}
              ${(d.renewalCount ?? 0) > 0 ? `<span class="badge badge-Renewed num">GH ${d.renewalCount}/2</span>` : ''}
              <span class="badge badge-${esc(d.status)}">${esc(statusText(d.status))}</span>
            </div>
          </div>

          <div style="display:flex;flex-wrap:wrap;gap:8px;margin-top:12px;">
            <button class="chip" data-copy-value="${esc(d.id)}" data-copy-label="Mã phiếu">Mã phiếu: ${esc(d.id)}</button>
            ${d.correlationId ? `<button class="chip" data-copy-value="${esc(d.correlationId)}" data-copy-label="Correlation ID">Trace: ${esc(d.correlationId)}</button>` : ''}
            ${d.idempotencyKey ? `<button class="chip" data-copy-value="${esc(d.idempotencyKey)}" data-copy-label="Idempotency-Key">Idempotency: ${esc(d.idempotencyKey)}</button>` : ''}
          </div>

          <div style="margin-top:12px;font-size:13px;">
            <strong>Ghi chú:</strong> ${esc(d.reasonMessage || 'Đang chờ xử lý...')}
            ${d.holdExpiresAtUtc ? ` · <span style="color:var(--amber-text);">Hạn giữ: ${formatTime(d.holdExpiresAtUtc)}</span>` : ''}
            ${d.dueAtUtc ? ` · <span style="color:var(--emerald-text);">Hạn trả: ${formatTime(d.dueAtUtc)}</span>` : ''}
          </div>

          <div class="steps-row num">
            <div class="step-box completed">
              <div class="step-label">Bước 1 · Library.API</div>
              <div class="step-name">Tiếp nhận (Pending)</div>
              <div class="step-ts">${formatTime(d.createdAt)}</div>
            </div>
            <div class="step-box ${rejected ? 'failed' : (d.processedAt ? 'completed' : '')}">
              <div class="step-label">Bước 2 · Library.Worker</div>
              <div class="step-name">${rejected ? 'Từ chối / Đã hủy' : 'Giữ sách (Reserved)'}</div>
              <div class="step-ts">${formatTime(d.processedAt)}</div>
            </div>
            <div class="step-box ${d.borrowedAt ? 'completed' : ''}">
              <div class="step-label">Bước 3 · Quầy thư viện</div>
              <div class="step-name">Nhận sách (Borrowed)</div>
              <div class="step-ts">${formatTime(d.borrowedAt)}</div>
            </div>
            <div class="step-box ${d.returnedAt ? 'completed' : ''}">
              <div class="step-label">Bước 4 · Hoàn tất</div>
              <div class="step-name">Trả sách (Returned)</div>
              <div class="step-ts">${formatTime(d.returnedAt)}</div>
            </div>
          </div>

          ${trailHtml}

          <details style="margin-top:14px;">
            <summary style="cursor:pointer;font-size:12.5px;color:var(--text-secondary);font-weight:500;">Xem dữ liệu JSON gốc từ máy chủ</summary>
            <pre class="json-box mono">${esc(JSON.stringify(d, null, 2))}</pre>
          </details>
        </div>
      `;
    } catch {
      out.innerHTML = '<div class="empty-box" style="color:var(--rose-text);border:1px solid var(--rose);border-radius:18px;background:var(--rose-soft);">Không thể kết nối tới Library API.</div>';
    } finally {
      this.finishTopLoader();
    }
  },

  async submitBook(ev) {
    ev.preventDefault();
    const payload = {
      title: document.getElementById('fBookTitle')?.value.trim() || '',
      author: document.getElementById('fBookAuthor')?.value.trim() || '',
      isbn: document.getElementById('fBookIsbn')?.value.trim() || '',
      totalCopies: parseInt(document.getElementById('fBookCopies')?.value, 10) || 1,
      description: document.getElementById('fBookDesc')?.value.trim() || ''
    };

    try {
      const res = await fetch(`${API_BASE}/books`, {
        method: 'POST',
        headers: authHeaders({ 'Content-Type': 'application/json' }),
        body: JSON.stringify(payload)
      });
      const data = await res.json().catch(() => ({}));
      if (this.handleHttpRejection(res, data, 'Thêm đầu sách mới yêu cầu đăng nhập tài khoản Thủ thư.')) return;
      if (!res.ok) {
        notify(esc(extractErrorMessage(data, 'Không thể lưu đầu sách mới.')), true);
        return;
      }

      document.getElementById('bookForm')?.reset();
      const copiesEl = document.getElementById('fBookCopies');
      if (copiesEl) copiesEl.value = '2';
      this.closeSheets();
      notify(`Đã thêm đầu sách <strong>${esc(data.title)}</strong> vào kho.`);
      await this.refreshAll();
    } catch {
      notify('Lỗi kết nối tới Library API khi thêm đầu sách mới.', true);
    }
  },

  async submitMember(ev) {
    ev.preventDefault();
    const payload = {
      fullName: document.getElementById('fMemberName')?.value.trim() || '',
      email: document.getElementById('fMemberEmail')?.value.trim() || '',
      phoneNumber: document.getElementById('fMemberPhone')?.value.trim() || ''
    };

    try {
      const res = await fetch(`${API_BASE}/users`, {
        method: 'POST',
        headers: authHeaders({ 'Content-Type': 'application/json' }),
        body: JSON.stringify(payload)
      });
      const data = await res.json().catch(() => ({}));
      if (this.handleHttpRejection(res, data, 'Đăng ký thẻ bạn đọc mới yêu cầu đăng nhập tài khoản Thủ thư.')) return;
      if (!res.ok) {
        notify(esc(extractErrorMessage(data, 'Không thể tạo thẻ bạn đọc.')), true);
        return;
      }

      document.getElementById('memberForm')?.reset();
      this.closeSheets();
      notify(`Đã tạo thẻ bạn đọc cho <strong>${esc(data.fullName)}</strong>.`);
      await this.loadMembers(data.id);
      await Promise.all([this.loadUserLoans(), this.loadTelemetry()]);
    } catch {
      notify('Lỗi kết nối tới Library API khi đăng ký thẻ bạn đọc.', true);
    }
  },

  openCommandPalette() {
    this.closeSheets();
    state.cmdOpen = true;
    document.getElementById('overlay')?.classList.add('open');
    document.getElementById('cmdModal')?.classList.add('open');
    const inp = document.getElementById('cmdInput');
    if (inp) {
      inp.value = '';
      this.renderCommandItems('');
      setTimeout(() => inp.focus(), 40);
    }
  },

  closeCommandPalette() {
    if (!state.cmdOpen) return;
    state.cmdOpen = false;
    document.getElementById('cmdModal')?.classList.remove('open');
  },

  renderCommandItems(query) {
    const q = query.trim().toLowerCase();
    const items = [];

    if (GUID_REGEX.test(query.trim())) {
      const guid = query.trim();
      items.push({
        label: `Tra cứu phiếu #${guid.slice(0, 8)}...`,
        sub: 'GET /reservations/{id}',
        run: () => this.openReservationDrawer(guid)
      });
    }

    const staffTag = this.isStaff() ? 'Thủ thư' : 'Thủ thư · Khóa';
    const baseCommands = [
      { label: 'Mở Danh mục sách & Đặt mượn', sub: 'Cổng Bạn đọc', run: () => this.switchView('catalog') },
      { label: 'Mở Tra cứu phiếu đặt mượn', sub: 'Cổng Bạn đọc', run: () => this.switchView('lookup') },
      { label: 'Mở Tổng quan hệ thống', sub: staffTag, run: () => this.switchView('dashboard') },
      { label: 'Mở Quản lý phiếu đặt mượn', sub: staffTag, run: () => this.switchView('manage') },
      { label: 'Mở Quản lý bạn đọc', sub: staffTag, run: () => this.switchView('members') },
      { label: 'Mở Hàng đợi, Outbox & Metrics', sub: staffTag, run: () => this.switchView('queues') },
      { label: 'Mở Nhật ký xử lý', sub: staffTag, run: () => this.switchView('audit') },
      { label: 'Mở Kiểm thử kịch bản phân tán', sub: staffTag, run: () => this.switchView('labs') },
      ...(this.isStaff() ? [
        { label: 'Chạy kịch bản Chặn gửi trùng (Idempotency-Key)', sub: 'Kiểm thử', run: () => { this.switchView('labs'); this.runLabIdempotencyKey(); } },
        { label: 'Xuất Excel (.csv) — Phiếu đặt mượn', sub: 'Thủ thư', run: () => this.exportCsv('reservations') },
        { label: 'Xuất Excel (.csv) — Nhật ký xử lý', sub: 'Thủ thư', run: () => this.exportCsv('audit') },
        { label: '+ Thêm đầu sách mới', sub: 'Thủ thư', run: () => this.openSheet('bookSheet') },
        { label: '+ Đăng ký bạn đọc mới', sub: 'Thủ thư', run: () => this.openSheet('memberSheet') }
      ] : []),
      ...(this.isGuest() ? [
        { label: 'Đăng nhập Bạn đọc', sub: 'Cổng Bạn đọc', run: () => this.goToLogin('catalog', { mode: 'reader' }) },
        { label: 'Đăng ký thẻ Bạn đọc mới', sub: 'Cổng Bạn đọc', run: () => this.goToLogin('catalog', { mode: 'register' }) }
      ] : []),
      ...(this.isReader() ? [
        { label: `Đăng xuất Bạn đọc (${state.readerUser?.fullName || ''})`, sub: 'Xác thực', run: () => this.handleReaderLogout() }
      ] : []),
      { label: state.staffToken ? 'Đăng xuất thủ thư' : 'Đăng nhập thủ thư', sub: 'Xác thực', run: () => this.handleStaffClick() },
      { label: 'Chuyển chế độ Sáng / Tối', sub: 'Giao diện', run: () => this.toggleTheme() }
    ];

    for (const c of baseCommands) {
      if (!q || c.label.toLowerCase().includes(q) || c.sub.toLowerCase().includes(q)) {
        items.push(c);
      }
    }

    const catalogSource = state.allBooks.length > 0 ? state.allBooks : state.books;
    for (const b of catalogSource.slice(0, 12)) {
      if (!q || b.title.toLowerCase().includes(q) || (b.author || '').toLowerCase().includes(q) || (b.isbn || '').toLowerCase().includes(q)) {
        items.push({
          label: `Sách: ${b.title}`,
          sub: `Còn ${b.availableCopies}/${b.totalCopies} bản · ${b.author}`,
          run: () => this.openBookDetail(b.id)
        });
      }
    }

    state.cmdItems = items.slice(0, 14);
    state.cmdIndex = 0;

    const list = document.getElementById('cmdList');
    if (!list) return;
    if (state.cmdItems.length === 0) {
      list.innerHTML = '<div class="empty-box" style="padding:18px;">Không tìm thấy lệnh hoặc sách phù hợp.</div>';
      return;
    }

    list.innerHTML = state.cmdItems.map((item, idx) => `
      <button class="cmd-item ${idx === 0 ? 'selected' : ''}" data-cmd-idx="${idx}">
        <span>${esc(item.label)}</span>
        <span class="cmd-item-sub">${esc(item.sub)}</span>
      </button>
    `).join('');
  },

  executeCommand(idx) {
    const item = state.cmdItems[idx];
    if (!item) return;
    this.closeSheets();
    item.run();
  },

  async refreshActiveViews() {
    if (document.hidden) return;
    if (state.refreshPromise) {
      state.refreshPending = true;
      return state.refreshPromise;
    }

    state.refreshPromise = (async () => {
      try {
        await this.loadTelemetry();
        if (state.tracker.id && state.tracker.phase !== 'idle') {
          await this.syncTrackedReservation();
        }
        if (state.activeView === 'dashboard' && this.isStaff()) await this.loadRecentActivity();
        else if (state.activeView === 'catalog') await Promise.all([this.loadBooks(), this.loadUserLoans()]);
        else if (state.activeView === 'manage' && this.isStaff()) await Promise.all([this.loadAllOrders(), this.loadOverdueAlerts()]);
        else if (state.activeView === 'audit' && this.isStaff()) await this.loadAuditLogs();
        else if (state.activeView === 'queues' && this.isStaff()) await this.loadPrometheusMetrics();
        else if (state.activeView === 'lookup') {
          const lookupVal = document.getElementById('lookupInput')?.value.trim() || '';
          if (GUID_REGEX.test(lookupVal)) {
            await this.lookupOrder();
          }
        }
      } finally {
        state.refreshPromise = null;
        if (state.refreshPending && !document.hidden) {
          state.refreshPending = false;
          this.refreshActiveViews();
        }
      }
    })();

    return state.refreshPromise;
  },

  async refreshAll(interactive = false) {
    const refreshBtn = document.getElementById('refreshBtn');
    const startedAt = performance.now();
    this.startTopLoader();
    if (interactive && refreshBtn) {
      refreshBtn.classList.add('is-spinning');
      refreshBtn.disabled = true;
    }
    try {
      await Promise.all([this.loadTelemetry(), this.loadBooks(), this.loadUserLoans()]);
      if (state.tracker.id && state.tracker.phase !== 'idle') {
        await this.syncTrackedReservation();
      }
      if (state.activeView === 'dashboard' && this.isStaff()) await this.loadRecentActivity();
      if (state.activeView === 'manage' && this.isStaff()) await Promise.all([this.loadAllOrders(), this.loadOverdueAlerts()]);
      if (state.activeView === 'audit' && this.isStaff()) await this.loadAuditLogs();
      if (state.activeView === 'queues' && this.isStaff()) await this.loadPrometheusMetrics();
    } finally {
      const minSpin = interactive ? Math.max(0, 440 - (performance.now() - startedAt)) : 0;
      setTimeout(() => {
        if (interactive && refreshBtn) {
          refreshBtn.classList.remove('is-spinning');
          refreshBtn.disabled = false;
        }
        this.finishTopLoader();
      }, minSpin);
    }
  },

  async runWithButtonLock(btn, fn) {
    if (btn instanceof HTMLButtonElement) {
      if (btn.disabled) return;
      btn.disabled = true;
      btn.classList.add('is-loading');
    }
    this.startTopLoader();
    try {
      await fn();
    } finally {
      this.finishTopLoader();
      if (btn instanceof HTMLButtonElement) {
        btn.classList.remove('is-loading');
        btn.disabled = false;
      }
    }
  },

  bindEvents() {
    // Đóng SSE ngay khi rời trang hoặc chuyển sang tab nền để không chiếm giới hạn 6 kết nối HTTP/1.1 của trình duyệt.
    window.addEventListener('beforeunload', () => this.disconnectSse(false));
    window.addEventListener('pagehide', () => this.disconnectSse(false));
    document.addEventListener('visibilitychange', () => {
      if (document.hidden) {
        clearTimeout(state.pollTimer);
        this.disconnectSse(true);
      } else {
        this.connectSse();
        this.refreshActiveViews();
      }
    });

    document.getElementById('sidebarToggleBtn')?.addEventListener('click', () => this.toggleSidebar());
    document.getElementById('sidebarReaderBox')?.addEventListener('click', () => {
      if (state.sidebarCollapsed) {
        this.toggleSidebar();
        setTimeout(() => document.getElementById('readerSelect')?.focus(), 230);
      }
    });
    document.getElementById('sidebarReaderSelfBox')?.addEventListener('click', (ev) => {
      if (ev.target instanceof Element && ev.target.closest('[data-action="reader-logout"]')) return;
      if (state.sidebarCollapsed) {
        this.toggleSidebar();
      }
    });
    document.getElementById('mobileMenuBtn')?.addEventListener('click', () => {
      document.getElementById('appShell')?.classList.toggle('mobile-nav-open');
    });
    document.getElementById('themeToggleBtn')?.addEventListener('click', () => this.toggleTheme());
    document.getElementById('refreshBtn')?.addEventListener('click', () => this.refreshAll(true));
    document.getElementById('staffBtn')?.addEventListener('click', () => this.handleStaffClick());
    document.getElementById('cmdOpenBtn')?.addEventListener('click', () => this.openCommandPalette());
    document.getElementById('overlay')?.addEventListener('click', () => this.closeSheets());

    document.getElementById('readerSelect')?.addEventListener('change', (e) => {
      this.selectActiveReader(e.target.value);
    });

    document.getElementById('catalogReaderSelect')?.addEventListener('change', (e) => {
      this.selectActiveReader(e.target.value);
    });

    document.getElementById('bookSearch')?.addEventListener('input', () => {
      clearTimeout(state.bookTimer);
      state.bookTimer = setTimeout(() => this.loadBooks(), 220);
    });

    document.getElementById('manageSearch')?.addEventListener('input', () => {
      clearTimeout(state.manageTimer);
      state.manageTimer = setTimeout(() => this.loadAllOrders(), 220);
    });

    document.getElementById('auditSearch')?.addEventListener('input', () => {
      clearTimeout(state.auditTimer);
      state.auditTimer = setTimeout(() => this.loadAuditLogs(), 220);
    });

    document.getElementById('bookForm')?.addEventListener('submit', e => this.submitBook(e));
    document.getElementById('memberForm')?.addEventListener('submit', e => this.submitMember(e));
    document.getElementById('lookupForm')?.addEventListener('submit', e => this.lookupOrder(e));

    const cmdInput = document.getElementById('cmdInput');
    cmdInput?.addEventListener('input', () => this.renderCommandItems(cmdInput.value));
    cmdInput?.addEventListener('keydown', (e) => {
      if (e.key === 'ArrowDown') {
        e.preventDefault();
        state.cmdIndex = Math.min(state.cmdItems.length - 1, state.cmdIndex + 1);
      } else if (e.key === 'ArrowUp') {
        e.preventDefault();
        state.cmdIndex = Math.max(0, state.cmdIndex - 1);
      } else if (e.key === 'Enter') {
        e.preventDefault();
        this.executeCommand(state.cmdIndex);
        return;
      } else {
        return;
      }
      document.querySelectorAll('#cmdList .cmd-item').forEach((el, idx) => {
        el.classList.toggle('selected', idx === state.cmdIndex);
      });
    });

    document.addEventListener('keydown', (e) => {
      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'k') {
        e.preventDefault();
        if (state.cmdOpen) this.closeSheets();
        else this.openCommandPalette();
        return;
      }

      if (e.key === 'Escape') {
        if (this.hasOpenOverlay()) {
          this.closeSheets();
        } else if (document.activeElement instanceof HTMLInputElement) {
          document.activeElement.blur();
        }
        return;
      }

      if (e.ctrlKey || e.metaKey || e.altKey) return;
      if (isTypingTarget(e.target) || this.hasOpenOverlay()) return;

      if (e.key === '/') {
        if (this.focusActiveSearchInput()) {
          e.preventDefault();
        }
      } else if (e.key.toLowerCase() === 'r') {
        e.preventDefault();
        this.refreshAll(true);
      }
    });

    // Event delegation qua thuộc tính data-* thay cho inline onclick để phòng tránh XSS.
    document.addEventListener('click', (e) => {
      const target = e.target;
      if (!(target instanceof Element)) return;

      const copyEl = target.closest('[data-copy-value]');
      if (copyEl) {
        e.stopPropagation();
        const val = copyEl.getAttribute('data-copy-value');
        const label = copyEl.getAttribute('data-copy-label') || 'Mã';
        if (val) copyId(val, label);
        return;
      }

      const cmdEl = target.closest('[data-cmd-idx]');
      if (cmdEl) {
        this.executeCommand(parseInt(cmdEl.getAttribute('data-cmd-idx'), 10));
        return;
      }

      const navEl = target.closest('[data-nav]');
      if (navEl) {
        e.preventDefault();
        this.switchView(navEl.getAttribute('data-nav'));
        return;
      }

      const actionEl = target.closest('[data-action]');
      if (actionEl) {
        const act = actionEl.getAttribute('data-action');
        if (act === 'close-sheets') this.closeSheets();
        else if (act === 'open-book-sheet') this.openSheet('bookSheet');
        else if (act === 'open-member-sheet') this.openSheet('memberSheet');
        else if (act === 'focus-reader-loans') this.focusReaderLoans();
        else if (act === 'reader-logout') this.handleReaderLogout();
        else if (act === 'toggle-tracker') this.toggleTracker();
        else if (act === 'toggle-overdue-panel') this.toggleOverduePanel();
        else if (act === 'refresh-overdue') this.runWithButtonLock(actionEl, () => this.loadOverdueAlerts());
        else if (act === 'tracker-inspect' && state.tracker.id) this.openReservationDrawer(state.tracker.id);
        else if (act === 'export-reservations') this.exportCsv('reservations');
        else if (act === 'export-audit') this.exportCsv('audit');
        else if (act === 'load-prometheus') this.loadPrometheusMetrics();
        else if (act === 'copy-prometheus') {
          const text = document.getElementById('prometheusBox')?.textContent || '';
          if (text) copyId(text, 'Prometheus Metrics');
        }
        else if (act === 'scroll-catalog') {
          document.getElementById('bookCatalogSurface')?.scrollIntoView({ behavior: 'smooth', block: 'start' });
        }
        else if (act === 'scroll-curl') {
          document.getElementById('vlCurlShowcase')?.scrollIntoView({ behavior: 'smooth', block: 'start' });
        }
        else if (act === 'copy-curl') {
          const cmd = this.buildVlCurlCommand();
          copyId(cmd, 'Lệnh cURL đặt mượn');
        }
        else if (act === 'lab-burst') this.runWithButtonLock(actionEl, () => this.runLabBurst());
        else if (act === 'lab-idempotency-key') this.runWithButtonLock(actionEl, () => this.runLabIdempotencyKey());
        else if (act === 'lab-idempotent-consumer') this.runWithButtonLock(actionEl, () => this.runLabIdempotentConsumer());
        else if (act === 'lab-poison') this.runWithButtonLock(actionEl, () => this.runLabPoison());
        else if (act === 'lab-replay-dlq') this.runWithButtonLock(actionEl, () => this.runLabReplayDlq());
        else if (act === 'lab-health-check') this.runWithButtonLock(actionEl, () => this.runLabHealthCheck());
        return;
      }

      const bookAvailEl = target.closest('[data-book-avail]');
      if (bookAvailEl) {
        state.bookAvailOnly = bookAvailEl.getAttribute('data-book-avail') === 'true';
        document.getElementById('filterBookAll')?.classList.toggle('active', !state.bookAvailOnly);
        document.getElementById('filterBookAvail')?.classList.toggle('active', state.bookAvailOnly);
        this.loadBooks();
        return;
      }

      const loanModeEl = target.closest('[data-loan-mode]');
      if (loanModeEl) {
        document.querySelectorAll('#userLoanSwitch .pill-option').forEach(b => b.classList.remove('active'));
        loanModeEl.classList.add('active');
        state.userLoanMode = loanModeEl.getAttribute('data-loan-mode') || 'all';
        this.loadUserLoans();
        return;
      }

      const manageStatusEl = target.closest('[data-manage-status]');
      if (manageStatusEl) {
        document.querySelectorAll('#manageStatusSwitch .pill-option').forEach(b => b.classList.remove('active'));
        manageStatusEl.classList.add('active');
        state.manageStatus = manageStatusEl.getAttribute('data-manage-status') || '';
        this.loadAllOrders();
        return;
      }

      const auditSvcEl = target.closest('[data-audit-svc]');
      if (auditSvcEl) {
        document.querySelectorAll('#auditServiceSwitch .pill-option').forEach(b => b.classList.remove('active'));
        auditSvcEl.classList.add('active');
        state.auditService = auditSvcEl.getAttribute('data-audit-svc') || '';
        this.loadAuditLogs();
        return;
      }

      const openBookEl = target.closest('[data-open-book]');
      if (openBookEl) {
        this.openBookDetail(openBookEl.getAttribute('data-open-book'));
        return;
      }

      const saveCopiesEl = target.closest('[data-save-book-copies]');
      if (saveCopiesEl) {
        this.saveBookCopies(saveCopiesEl.getAttribute('data-save-book-copies'));
        return;
      }

      const reserveEl = target.closest('[data-reserve-book]');
      if (reserveEl) {
        this.runWithButtonLock(reserveEl, () => this.reserveSingle(reserveEl.getAttribute('data-reserve-book')));
        return;
      }

      const drawerReserveEl = target.closest('[data-drawer-reserve-book]');
      if (drawerReserveEl) {
        const bookId = drawerReserveEl.getAttribute('data-drawer-reserve-book');
        this.closeSheets();
        this.reserveSingle(bookId);
        return;
      }

      const burstEl = target.closest('[data-burst-book]');
      if (burstEl) {
        const cnt = parseInt(burstEl.getAttribute('data-burst-count') || '3', 10);
        this.runWithButtonLock(burstEl, () => this.reserveBurst(burstEl.getAttribute('data-burst-book'), cnt));
        return;
      }

      const chooseMemberEl = target.closest('[data-choose-member]');
      if (chooseMemberEl) {
        this.chooseMember(chooseMemberEl.getAttribute('data-choose-member'), false);
        return;
      }

      const viewMemberLoansEl = target.closest('[data-view-member-loans]');
      if (viewMemberLoansEl) {
        this.chooseMember(viewMemberLoansEl.getAttribute('data-view-member-loans'), true);
        return;
      }

      const statusBtn = target.closest('[data-status-id]');
      if (statusBtn) {
        e.stopPropagation();
        this.changeStatus(statusBtn.getAttribute('data-status-id'), statusBtn.getAttribute('data-new-status'), false);
        return;
      }

      const drawerStatusBtn = target.closest('[data-drawer-status-id]');
      if (drawerStatusBtn) {
        this.changeStatus(drawerStatusBtn.getAttribute('data-drawer-status-id'), drawerStatusBtn.getAttribute('data-new-status'), true);
        return;
      }

      const renewBtn = target.closest('[data-renew-id]');
      if (renewBtn) {
        e.stopPropagation();
        this.runWithButtonLock(renewBtn, () => this.renewLoan(renewBtn.getAttribute('data-renew-id'), false));
        return;
      }

      const drawerRenewBtn = target.closest('[data-drawer-renew-id]');
      if (drawerRenewBtn) {
        this.runWithButtonLock(drawerRenewBtn, () => this.renewLoan(drawerRenewBtn.getAttribute('data-drawer-renew-id'), true));
        return;
      }

      const cancelBtn = target.closest('[data-cancel-id]');
      if (cancelBtn) {
        e.stopPropagation();
        this.cancelOrder(cancelBtn.getAttribute('data-cancel-id'), false);
        return;
      }

      const drawerCancelBtn = target.closest('[data-drawer-cancel-id]');
      if (drawerCancelBtn) {
        this.cancelOrder(drawerCancelBtn.getAttribute('data-drawer-cancel-id'), true);
        return;
      }

      const republishBtn = target.closest('[data-republish-id]');
      if (republishBtn) {
        this.republishSingle(republishBtn.getAttribute('data-republish-id'));
        return;
      }

      const inspectEl = target.closest('[data-inspect-order]');
      if (inspectEl) {
        this.inspectOrder(inspectEl.getAttribute('data-inspect-order'));
        return;
      }

      const drawerOrderEl = target.closest('[data-drawer-order]');
      if (drawerOrderEl) {
        e.stopPropagation();
        this.openReservationDrawer(drawerOrderEl.getAttribute('data-drawer-order'));
        return;
      }

      const vlCurlBookEl = target.closest('[data-vl-curl-book]');
      if (vlCurlBookEl) {
        state.vlCurlBookId = vlCurlBookEl.getAttribute('data-vl-curl-book') || '';
        this.renderVlCurlShowcase();
        return;
      }

      const vlCapEl = target.closest('[data-vl-cap]');
      if (vlCapEl) {
        const key = vlCapEl.getAttribute('data-vl-cap') || 'reservations';
        this.renderVlProtocolCard(key);
        return;
      }

      const rowOrderEl = target.closest('[data-row-order]');
      if (rowOrderEl) {
        this.openReservationDrawer(rowOrderEl.getAttribute('data-row-order'));
      }
    });
  },

  buildVlCurlCommand() {
    const books = state.allBooks && state.allBooks.length ? state.allBooks : state.books;
    const selectedBook = books.find(b => b.id === state.vlCurlBookId) || books[0];
    const bookId = selectedBook ? selectedBook.id : 'cccccccc-cccc-cccc-cccc-cccccccccccc';
    const userId = this.getActiveReaderId() || '<USER_ID_CUA_BAN>';
    const origin = window.location.origin || 'http://localhost:8088';
    return [
      `curl -X POST ${origin}/api/reservations \\`,
      `  -H "Content-Type: application/json" \\`,
      `  -H "Idempotency-Key: demo-req-001" \\`,
      `  -d '{`,
      `    "bookId": "${bookId}",`,
      `    "userId": "${userId}"`,
      `  }'`
    ].join('\n');
  },

  renderVlCurlShowcase() {
    const listEl = document.getElementById('vlCurlBookList');
    const codeEl = document.getElementById('vlCurlCode');
    const baseEl = document.getElementById('vlProtoBaseUrl');
    if (baseEl && window.location.origin) {
      baseEl.textContent = `${window.location.origin}/api`;
    }

    const books = state.allBooks && state.allBooks.length ? state.allBooks : state.books;
    if (!state.vlCurlBookId && books.length > 0) {
      state.vlCurlBookId = books[0].id;
    }

    if (listEl) {
      if (!books.length) {
        listEl.innerHTML = '<div class="vl-live-row-empty">Chưa có đầu sách nào trong kho.</div>';
      } else {
        listEl.innerHTML = books.slice(0, 5).map(b => {
          const selected = b.id === state.vlCurlBookId;
          const stockCls = b.availableCopies <= 0 ? 'is-out' : (b.availableCopies === 1 ? 'is-low' : '');
          return `
            <button type="button" class="vl-live-row ${selected ? 'is-selected' : ''}" data-vl-curl-book="${esc(b.id)}">
              <div class="vl-live-row-main">
                <div class="vl-live-row-title">${esc(b.title)}</div>
                <div class="vl-live-row-sub">${esc(b.author || 'Thư viện Phân tán')} · <span class="mono">${esc(b.id.slice(0, 8))}</span></div>
              </div>
              <span class="vl-live-row-stock num ${stockCls}">${b.availableCopies} / ${b.totalCopies}</span>
            </button>
          `;
        }).join('');
      }
    }

    if (codeEl) {
      const cmd = this.buildVlCurlCommand();
      codeEl.innerHTML = `${esc(`$ ${cmd}`)}\n\n<span class="vl-term-ok">HTTP/1.1 202 Accepted</span>\n<span class="vl-term-res">{"status":"Pending","publishedToQueue":true,"message":"Yêu cầu đã được đưa vào hàng đợi xử lý."}</span>`;
    }
  },

  renderVlProtocolCard(key) {
    state.vlActiveCap = key;
    document.querySelectorAll('#vlCapList .vl-cap-item').forEach(btn => {
      btn.classList.toggle('is-active', btn.getAttribute('data-vl-cap') === key);
    });

    const body = document.getElementById('vlProtoBody');
    if (!body) return;

    const specs = {
      reservations: [
        {
          title: 'Luồng đặt mượn bất đồng bộ & Gia hạn',
          routes: ['POST /reservations', 'GET  /reservations/{id}', 'POST /reservations/{id}/cancel', 'POST /reservations/{id}/renew', 'GET  /reservations/overdue'],
          support: 'Transactional Outbox · RabbitMQ · Atomic SQL · Max 2 lần gia hạn',
          params: 'bookId, userId, extraDays, Idempotency-Key, X-Correlation-ID'
        },
        {
          title: 'Vận hành & Xuất báo cáo Thủ thư',
          routes: ['GET  /reservations', 'PUT  /reservations/{id}/status', 'GET  /reservations/export.csv'],
          support: 'Chuyển trạng thái Borrowed/Returned · CSV UTF-8 BOM chống formula injection',
          params: 'status, search, page, pageSize, Authorization: Bearer <token>'
        }
      ],
      catalog: [
        {
          title: 'Danh mục & Tồn kho sách',
          routes: ['GET  /books', 'GET  /books/{id}', 'POST /books', 'PUT  /books/{id}'],
          support: 'Tìm theo nhan đề/tác giả/ISBN · Lọc bản khả dụng · Điều chỉnh tổng bản nguyên tử',
          params: 'search, availableOnly, page, pageSize, X-Total-Count'
        },
        {
          title: 'Thẻ bạn đọc & Sách đang giữ/mượn',
          routes: ['GET  /users', 'POST /users', 'GET  /users/{userId}/reservations'],
          support: 'Kiểm tra trùng Email · Lọc phiếu hoạt động hoặc theo 5 trạng thái',
          params: 'activeOnly, status, fullName, email, phoneNumber'
        }
      ],
      auth: [
        {
          title: 'Xác thực Bạn đọc & Bảo mật riêng tư (Zero PII)',
          routes: ['POST /auth/reader/register', 'POST /auth/reader/login', 'GET  /auth/reader/me', 'POST /auth/reader/logout'],
          support: 'Mật khẩu băm PBKDF2-SHA256 · Bearer Token HMAC-SHA256 riêng tư · Khóa GET /users chỉ cho Thủ thư',
          params: 'fullName, email, phoneNumber, password, Authorization: Bearer <readerToken>'
        },
        {
          title: 'Xác thực Thủ thư & Thu hồi phiên (Revocation)',
          routes: ['POST /auth/login', 'GET  /auth/me', 'POST /auth/logout', 'GET  /users (Thủ thư)'],
          support: 'Bearer Token HMAC-SHA256 kèm mã jti · Thu hồi ngay lập tức khi đăng xuất · Rate Limit 15/phút',
          params: 'username, password, RequireLibrarianEndpointFilter'
        }
      ],
      observability: [
        {
          title: 'Cập nhật trực tiếp SSE & Chẩn đoán DLQ',
          routes: ['GET  /events/stream', 'POST /diagnostics/republish/{id}', 'POST /diagnostics/poison-message', 'POST /diagnostics/replay-dlq'],
          support: 'Server-Sent Events heartbeat 15s · Retry 3 lần (1s → 2s → 4s) · Phát lại DLQ',
          params: 'maxCount (1..100), X-Correlation-ID'
        },
        {
          title: 'Health Check, Snapshot & Prometheus/Grafana',
          routes: ['GET  /health', 'GET  /queues', 'GET  /dashboard/snapshot', 'GET  /metrics', 'GET  /metrics/summary'],
          support: 'Prometheus text/plain 0.0.4 · Working Set/GC Heap/Status Class · Profile --profile monitoring',
          params: '200 Healthy / 503 Degraded, Brotli/Gzip'
        }
      ]
    };

    const groups = specs[key] || specs.reservations;
    body.innerHTML = groups.map(g => `
      <div class="vl-proto-group">
        <div class="vl-proto-group-title">${esc(g.title)}</div>
        <div class="vl-proto-row">
          <span class="vl-proto-k">Route</span>
          <div class="vl-proto-routes mono">${g.routes.map(r => `<span>${esc(r)}</span>`).join('')}</div>
        </div>
        <div class="vl-proto-row">
          <span class="vl-proto-k">Hỗ trợ</span>
          <span class="vl-proto-v">${esc(g.support)}</span>
        </div>
        <div class="vl-proto-row">
          <span class="vl-proto-k">Tham số</span>
          <span class="vl-proto-params mono">${esc(g.params)}</span>
        </div>
      </div>
    `).join('');
  },

  async init() {
    state.topLoaderCount = 1;
    // Bảo hiểm an toàn: luôn ẩn preloader sau tối đa 2.6 giây kể cả khi API chậm/tắt.
    const safetyTimer = setTimeout(() => this.hidePagePreloader(), 2600);

    try {
      this.applyTheme();
      this.applySidebar();
      this.renderPipelineTracker();
      this.renderVlProtocolCard(state.vlActiveCap);
      this.bindEvents();

      const params = new URLSearchParams(window.location.search);
      const hasViewParam = params.has('view');
      const requestedView = this.normalizeViewName(params.get('view'));
      if (hasViewParam && window.history && typeof window.history.replaceState === 'function') {
        window.history.replaceState(null, '', '/');
      }

      const sessionState = await this.validateStoredSession();
      if (sessionState === 'expired') {
        if (requestedView && ADMIN_VIEWS.has(requestedView)) {
          this.goToLogin(requestedView, { expired: true, mode: 'staff' });
          return;
        }
        notify('Phiên đăng nhập thủ thư đã hết hạn, vui lòng đăng nhập lại khi thao tác quản trị.');
      }

      if (!this.isStaff()) {
        const readerState = await this.validateReaderSession();
        if (readerState === 'expired') {
          notify('Phiên đăng nhập Bạn đọc đã hết hạn, vui lòng đăng nhập lại để đặt mượn sách.');
        }
      }

      const initTasks = [this.loadTelemetry()];
      if (this.isStaff()) {
        initTasks.push(this.loadMembers());
      }
      await Promise.all(initTasks);
      this.syncAuthUi();
      this.renderVlCurlShowcase();

      if (requestedView) {
        this.switchView(requestedView);
        if (requestedView !== 'catalog') {
          await this.loadBooks();
        }
      } else if (this.isStaff()) {
        this.switchView('dashboard');
        await this.loadBooks();
      } else {
        this.switchView('catalog');
      }

      this.connectSse();
    } finally {
      clearTimeout(safetyTimer);
      this.hidePagePreloader();
    }
  }
};

window.app = app;
window.addEventListener('DOMContentLoaded', () => app.init());
