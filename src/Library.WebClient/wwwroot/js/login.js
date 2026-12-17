(() => {
  const API_BASE = '/api';

  const VIEW_LABELS = {
    dashboard: 'Tổng quan hệ thống',
    manage: 'Quản lý phiếu mượn',
    members: 'Quản lý bạn đọc',
    queues: 'Hàng đợi & Outbox',
    audit: 'Nhật ký xử lý',
    labs: 'Kiểm thử kịch bản',
    catalog: 'Danh mục sách',
    lookup: 'Tra cứu phiếu'
  };

  const ADMIN_VIEWS = new Set(['dashboard', 'manage', 'members', 'queues', 'audit', 'labs']);

  const MODE_META = {
    reader: {
      pageTitle: 'Đăng nhập Bạn đọc — Thư viện Phân tán (.NET 10)',
      badge: 'CỔNG BẠN ĐỌC · XÁC THỰC RIÊNG TƯ',
      heading: 'Đăng nhập Bạn đọc',
      subtitle: 'Đăng nhập bằng email thẻ bạn đọc để đặt mượn sách, theo dõi hạn giữ/hạn trả và xem phiếu mượn của riêng bạn.',
      hintHtml: 'Tài khoản mẫu Bạn đọc: <code class="mono">an.nguyen@library.edu.vn</code> / <code class="mono">123456</code>',
      iconSvg: '<svg width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M20 21v-2a4 4 0 0 0-4-4H8a4 4 0 0 0-4 4v2"/><circle cx="12" cy="7" r="4"/></svg>',
      formId: 'readerLoginForm',
      focusId: 'readerEmail'
    },
    register: {
      pageTitle: 'Đăng ký thẻ Bạn đọc — Thư viện Phân tán (.NET 10)',
      badge: 'ĐĂNG KÝ THẺ MỚI · KÍCH HOẠT TỨC THÌ',
      heading: 'Đăng ký thẻ Bạn đọc',
      subtitle: 'Tạo thẻ thư viện trực tuyến trong vài giây để đặt mượn sách ngay lập tức. Thông tin cá nhân luôn được bảo mật riêng tư.',
      hintHtml: 'Đã có thẻ bạn đọc? <button type="button" class="text-action" data-switch-mode="reader">Đăng nhập bằng Email &rarr;</button>',
      iconSvg: '<svg width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M16 21v-2a4 4 0 0 0-4-4H5a4 4 0 0 0-4 4v2"/><circle cx="8.5" cy="7" r="4"/><line x1="20" y1="8" x2="20" y2="14"/><line x1="23" y1="11" x2="17" y2="11"/></svg>',
      formId: 'readerRegisterForm',
      focusId: 'regFullName'
    },
    staff: {
      pageTitle: 'Đăng nhập Thủ thư — Thư viện Phân tán (.NET 10)',
      badge: 'KHU QUẢN TRỊ THỦ THƯ · HMAC-SHA256',
      heading: 'Đăng nhập Thủ thư',
      subtitle: 'Xác thực tài khoản quản trị (Bearer Token HMAC-SHA256) để truy cập giám sát hệ thống phân tán, quản lý kho sách, giao/nhận trả sách và phát lại DLQ.',
      hintHtml: 'Tài khoản mặc định: <code class="mono">thuthu</code> / <code class="mono">123456</code> — cấu hình qua <code class="mono">StaffAuth</code>',
      iconSvg: '<svg width="25" height="25" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z"/><rect x="9" y="11" width="6" height="5" rx="1.2"/><path d="M10.2 11V9.5a1.8 1.8 0 0 1 3.6 0V11"/></svg>',
      formId: 'loginForm',
      focusId: 'loginUsername'
    }
  };

  function resolveSafeView(raw, fallback) {
    const cleaned = String(raw || '').trim().toLowerCase();
    const normalized = cleaned === 'lab' ? 'labs' : cleaned;
    return Object.prototype.hasOwnProperty.call(VIEW_LABELS, normalized) ? normalized : fallback;
  }

  function resolveInitialMode(params) {
    const rawMode = String(params.get('mode') || '').trim().toLowerCase();
    if (rawMode === 'reader' || rawMode === 'register' || rawMode === 'staff') {
      return rawMode;
    }

    const rawNext = String(params.get('next') || '').trim().toLowerCase();
    const normalizedNext = rawNext === 'lab' ? 'labs' : rawNext;
    if (ADMIN_VIEWS.has(normalizedNext)) {
      return 'staff';
    }
    if (normalizedNext === 'catalog' || normalizedNext === 'lookup') {
      return 'reader';
    }

    return 'reader';
  }

  function newCorrelationId() {
    if (globalThis.crypto && typeof globalThis.crypto.randomUUID === 'function') {
      return `login-${globalThis.crypto.randomUUID().slice(0, 12)}`;
    }
    return `login-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 8)}`;
  }

  function extractErrorMessage(data, fallback) {
    if (!data || typeof data !== 'object') return fallback;
    if (data.errors && typeof data.errors === 'object') {
      const firstKey = Object.keys(data.errors)[0];
      const firstVal = firstKey ? data.errors[firstKey] : null;
      if (Array.isArray(firstVal) && firstVal.length > 0) {
        return String(firstVal[0]);
      }
    }
    return data.message || data.detail || data.title || fallback;
  }

  let currentTheme = localStorage.getItem('lib_theme') === 'dark' ? 'dark' : 'light';
  let activeMode = 'reader';
  let hasExplicitNext = false;
  let safeStaffNext = 'dashboard';
  let safeReaderNext = 'catalog';

  function applyTheme(theme) {
    currentTheme = theme === 'dark' ? 'dark' : 'light';
    document.documentElement.setAttribute('data-theme', currentTheme);
    const icon = document.getElementById('loginThemeIcon');
    const label = document.getElementById('loginThemeLabel');
    if (icon) {
      icon.innerHTML = currentTheme === 'dark'
        ? '<circle cx="12" cy="12" r="5"/><line x1="12" y1="1" x2="12" y2="3"/><line x1="12" y1="21" x2="12" y2="23"/><line x1="4.22" y1="4.22" x2="5.64" y2="5.64"/><line x1="18.36" y1="18.36" x2="19.78" y2="19.78"/><line x1="1" y1="12" x2="3" y2="12"/><line x1="21" y1="12" x2="23" y2="12"/><line x1="4.22" y1="19.78" x2="5.64" y2="18.36"/><line x1="18.36" y1="5.64" x2="19.78" y2="4.22"/>'
        : '<path d="M21 12.79A9 9 0 1 1 11.21 3 7 7 0 0 0 21 12.79z"/>';
    }
    if (label) {
      label.textContent = currentTheme === 'dark' ? 'Chế độ Sáng' : 'Chế độ Tối';
    }
  }

  function showAlert(message, kind = 'error') {
    const box = document.getElementById('loginAlert');
    if (!box) return;
    box.className = `login-alert is-${kind}`;
    box.textContent = message;
    box.hidden = false;
  }

  function clearAlert() {
    const box = document.getElementById('loginAlert');
    if (!box) return;
    box.hidden = true;
    box.textContent = '';
  }

  function clearStoredStaff() {
    localStorage.removeItem('lib_staff_token');
    localStorage.removeItem('lib_staff_name');
    localStorage.removeItem('lib_staff_user');
  }

  function clearStoredReader() {
    localStorage.removeItem('lib_reader_token');
    localStorage.removeItem('lib_reader_user');
  }

  function saveReaderSession(token, user) {
    clearStoredStaff();
    const cleanUser = {
      id: user.id,
      fullName: user.fullName || '',
      email: user.email || '',
      phoneNumber: user.phoneNumber || ''
    };
    localStorage.setItem('lib_reader_token', token);
    localStorage.setItem('lib_reader_user', JSON.stringify(cleanUser));
  }

  function saveStaffSession(token, username) {
    clearStoredReader();
    localStorage.setItem('lib_staff_token', token);
    localStorage.setItem('lib_staff_name', username);
    localStorage.setItem('lib_staff_user', username);
  }

  const loaderStartMs = performance.now();
  let preloaderHidden = false;

  function startTopLoader() {
    const top = document.getElementById('topLoader');
    if (!top) return;
    top.classList.remove('is-done');
    top.classList.add('is-active');
  }

  function finishTopLoader() {
    const top = document.getElementById('topLoader');
    if (!top) return;
    top.classList.add('is-done');
    setTimeout(() => top.classList.remove('is-active', 'is-done'), 220);
  }

  function hidePreloader() {
    if (preloaderHidden) return;
    preloaderHidden = true;
    const el = document.getElementById('pagePreloader');
    const wait = Math.max(0, 240 - (performance.now() - loaderStartMs));
    setTimeout(() => {
      finishTopLoader();
      if (!el) return;
      el.classList.add('is-hidden');
      setTimeout(() => {
        if (preloaderHidden) el.style.display = 'none';
      }, 360);
    }, wait);
  }

  function redirectToApp(targetView) {
    startTopLoader();
    window.location.replace(`/?view=${encodeURIComponent(targetView)}`);
  }

  function setMode(mode, { focus = true, preserveAlert = false } = {}) {
    const nextMode = MODE_META[mode] ? mode : 'reader';
    activeMode = nextMode;
    const meta = MODE_META[nextMode];

    if (!preserveAlert) clearAlert();

    document.title = meta.pageTitle;

    document.querySelectorAll('#loginModeTabs .login-mode-tab').forEach(btn => {
      const selected = btn.getAttribute('data-login-mode') === nextMode;
      btn.classList.toggle('is-active', selected);
      btn.setAttribute('aria-selected', selected ? 'true' : 'false');
    });

    const emblem = document.getElementById('loginEmblem');
    if (emblem) emblem.innerHTML = meta.iconSvg;

    const badge = document.getElementById('loginTargetBadge');
    if (badge) {
      if (nextMode === 'staff' && hasExplicitNext && ADMIN_VIEWS.has(safeStaffNext)) {
        badge.textContent = `Mở sau đăng nhập: ${VIEW_LABELS[safeStaffNext]}`;
      } else {
        badge.textContent = meta.badge;
      }
    }

    const heading = document.getElementById('loginHeading');
    if (heading) heading.textContent = meta.heading;

    const subtitle = document.getElementById('loginSubtitle');
    if (subtitle) subtitle.textContent = meta.subtitle;

    const hint = document.getElementById('loginHintBox');
    if (hint) hint.innerHTML = meta.hintHtml;

    ['readerLoginForm', 'readerRegisterForm', 'loginForm'].forEach(formId => {
      const form = document.getElementById(formId);
      if (form) form.hidden = formId !== meta.formId;
    });

    if (focus) {
      const input = document.getElementById(meta.focusId);
      if (input) {
        setTimeout(() => input.focus(), 20);
      }
    }
  }

  async function checkExistingSession(alreadyExpired) {
    if (activeMode === 'staff') {
      const token = localStorage.getItem('lib_staff_token') || '';
      if (!token) return;

      try {
        const res = await fetch(`${API_BASE}/auth/me`, {
          headers: {
            'X-Correlation-ID': newCorrelationId(),
            Authorization: `Bearer ${token}`
          }
        });

        if (res.ok) {
          const data = await res.json().catch(() => ({}));
          if (data.username) {
            localStorage.setItem('lib_staff_name', data.username);
            localStorage.setItem('lib_staff_user', data.username);
          }
          redirectToApp(safeStaffNext);
          return;
        }

        if (res.status === 401) {
          clearStoredStaff();
          if (!alreadyExpired) {
            showAlert('Phiên Thủ thư đã hết hạn, vui lòng đăng nhập lại.', 'warn');
          }
        }
      } catch {
        // Giữ form đăng nhập để người dùng có thể thử lại khi API sẵn sàng.
      }
      return;
    }

    // Chế độ Bạn đọc hoặc Đăng ký thẻ: kiểm tra phiên Bạn đọc hiện hành nếu có.
    const readerToken = localStorage.getItem('lib_reader_token') || '';
    if (!readerToken) return;

    try {
      const res = await fetch(`${API_BASE}/auth/reader/me`, {
        headers: {
          'X-Correlation-ID': newCorrelationId(),
          Authorization: `Bearer ${readerToken}`
        }
      });

      if (res.ok) {
        const data = await res.json().catch(() => ({}));
        if (data.user && data.user.id) {
          saveReaderSession(readerToken, data.user);
          redirectToApp(safeReaderNext);
          return;
        }
      }

      if (res.status === 401) {
        clearStoredReader();
        if (!alreadyExpired) {
          showAlert('Phiên Bạn đọc đã hết hạn, vui lòng đăng nhập lại.', 'warn');
        }
      }
    } catch {
      // Bỏ qua khi API tạm gián đoạn.
    }
  }

  function setFormSubmitting(formId, btnId, submitting, idleLabel, busyLabel) {
    const form = document.getElementById(formId);
    const btn = document.getElementById(btnId);
    if (form) {
      form.querySelectorAll('input').forEach(inp => {
        inp.disabled = submitting;
      });
    }
    if (btn) {
      btn.disabled = submitting;
      btn.classList.toggle('is-loading', submitting);
      btn.textContent = submitting ? busyLabel : idleLabel;
    }
    if (submitting) startTopLoader();
    else finishTopLoader();
  }

  function handleCommonHttpErrors(res, data, defaultMessage) {
    if (res.status === 429) {
      const retryAfter = res.headers.get('Retry-After');
      const waitText = retryAfter ? ` Vui lòng thử lại sau ${retryAfter} giây.` : '';
      showAlert(
        `${extractErrorMessage(data, 'Bạn đã gửi yêu cầu quá nhiều lần (HTTP 429).')}${waitText}`,
        'warn'
      );
      return true;
    }

    if (res.status === 502 || res.status === 503 || res.status === 504) {
      showAlert(
        extractErrorMessage(data, `Library API hiện chưa sẵn sàng (HTTP ${res.status}). Vui lòng kiểm tra dịch vụ backend và thử lại.`),
        'error'
      );
      return true;
    }

    if (!res.ok) {
      showAlert(extractErrorMessage(data, `${defaultMessage} (HTTP ${res.status}).`), 'error');
      return true;
    }

    return false;
  }

  async function handleReaderLoginSubmit(ev) {
    ev.preventDefault();
    clearAlert();

    const emailInp = document.getElementById('readerEmail');
    const passInp = document.getElementById('readerPassword');
    const email = emailInp ? emailInp.value.trim() : '';
    const password = passInp ? passInp.value : '';

    if (!email || !password) {
      showAlert('Vui lòng nhập đầy đủ email thẻ bạn đọc và mật khẩu.', 'error');
      if (!email && emailInp) emailInp.focus();
      else if (passInp) passInp.focus();
      return;
    }

    setFormSubmitting('readerLoginForm', 'readerLoginSubmitBtn', true, 'Đăng nhập Bạn đọc', 'Đang xác thực...');
    try {
      const res = await fetch(`${API_BASE}/auth/reader/login`, {
        method: 'POST',
        headers: {
          'Content-Type': 'application/json',
          'X-Correlation-ID': newCorrelationId()
        },
        body: JSON.stringify({ email, password })
      });

      const data = await res.json().catch(() => ({}));

      if (res.status === 401) {
        showAlert(extractErrorMessage(data, 'Email hoặc mật khẩu bạn đọc không chính xác.'), 'error');
        setFormSubmitting('readerLoginForm', 'readerLoginSubmitBtn', false, 'Đăng nhập Bạn đọc', 'Đang xác thực...');
        if (passInp) {
          passInp.value = '';
          passInp.focus();
        }
        return;
      }

      if (handleCommonHttpErrors(res, data, 'Đăng nhập Bạn đọc thất bại')) {
        setFormSubmitting('readerLoginForm', 'readerLoginSubmitBtn', false, 'Đăng nhập Bạn đọc', 'Đang xác thực...');
        return;
      }

      if (!data.token || !data.user || !data.user.id) {
        showAlert('Phản hồi xác thực không hợp lệ từ máy chủ.', 'error');
        setFormSubmitting('readerLoginForm', 'readerLoginSubmitBtn', false, 'Đăng nhập Bạn đọc', 'Đang xác thực...');
        return;
      }

      saveReaderSession(data.token, data.user);
      redirectToApp(safeReaderNext);
    } catch {
      showAlert('Không thể kết nối tới Library API. Vui lòng kiểm tra dịch vụ đang chạy rồi thử lại.', 'error');
      setFormSubmitting('readerLoginForm', 'readerLoginSubmitBtn', false, 'Đăng nhập Bạn đọc', 'Đang xác thực...');
    }
  }

  async function handleReaderRegisterSubmit(ev) {
    ev.preventDefault();
    clearAlert();

    const nameInp = document.getElementById('regFullName');
    const emailInp = document.getElementById('regEmail');
    const phoneInp = document.getElementById('regPhone');
    const passInp = document.getElementById('regPassword');

    const fullName = nameInp ? nameInp.value.trim() : '';
    const email = emailInp ? emailInp.value.trim() : '';
    const phoneNumber = phoneInp ? phoneInp.value.trim() : '';
    const password = passInp ? passInp.value : '';

    if (!fullName) {
      showAlert('Vui lòng nhập họ và tên đầy đủ của bạn đọc.', 'error');
      nameInp?.focus();
      return;
    }

    if (!email || !/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(email)) {
      showAlert('Vui lòng nhập địa chỉ email hợp lệ.', 'error');
      emailInp?.focus();
      return;
    }

    if (password.length < 6) {
      showAlert('Mật khẩu phải có ít nhất 6 ký tự.', 'error');
      passInp?.focus();
      return;
    }

    setFormSubmitting(
      'readerRegisterForm',
      'readerRegisterSubmitBtn',
      true,
      'Đăng ký thẻ & Vào Cổng Bạn đọc',
      'Đang tạo thẻ bạn đọc...'
    );

    try {
      const res = await fetch(`${API_BASE}/auth/reader/register`, {
        method: 'POST',
        headers: {
          'Content-Type': 'application/json',
          'X-Correlation-ID': newCorrelationId()
        },
        body: JSON.stringify({
          fullName,
          email,
          phoneNumber: phoneNumber || null,
          password
        })
      });

      const data = await res.json().catch(() => ({}));

      if (res.status === 409) {
        showAlert(extractErrorMessage(data, 'Email này đã được đăng ký thẻ bạn đọc. Hãy chuyển sang mục "Bạn đọc" để đăng nhập.'), 'warn');
        setFormSubmitting('readerRegisterForm', 'readerRegisterSubmitBtn', false, 'Đăng ký thẻ & Vào Cổng Bạn đọc', 'Đang tạo thẻ bạn đọc...');
        emailInp?.focus();
        return;
      }

      if (handleCommonHttpErrors(res, data, 'Đăng ký thẻ bạn đọc thất bại')) {
        setFormSubmitting('readerRegisterForm', 'readerRegisterSubmitBtn', false, 'Đăng ký thẻ & Vào Cổng Bạn đọc', 'Đang tạo thẻ bạn đọc...');
        return;
      }

      if (!data.token || !data.user || !data.user.id) {
        showAlert('Tạo thẻ thành công nhưng không nhận được phiên đăng nhập từ máy chủ.', 'error');
        setFormSubmitting('readerRegisterForm', 'readerRegisterSubmitBtn', false, 'Đăng ký thẻ & Vào Cổng Bạn đọc', 'Đang tạo thẻ bạn đọc...');
        return;
      }

      saveReaderSession(data.token, data.user);
      redirectToApp('catalog');
    } catch {
      showAlert('Không thể kết nối tới Library API. Vui lòng kiểm tra dịch vụ đang chạy rồi thử lại.', 'error');
      setFormSubmitting('readerRegisterForm', 'readerRegisterSubmitBtn', false, 'Đăng ký thẻ & Vào Cổng Bạn đọc', 'Đang tạo thẻ bạn đọc...');
    }
  }

  async function handleStaffSubmit(ev) {
    ev.preventDefault();
    clearAlert();

    const userInp = document.getElementById('loginUsername');
    const passInp = document.getElementById('loginPassword');
    const username = userInp ? userInp.value.trim() : '';
    const password = passInp ? passInp.value : '';

    if (!username || !password) {
      showAlert('Vui lòng nhập đầy đủ tên đăng nhập và mật khẩu Thủ thư.', 'error');
      if (!username && userInp) userInp.focus();
      else if (passInp) passInp.focus();
      return;
    }

    setFormSubmitting('loginForm', 'loginSubmitBtn', true, 'Đăng nhập vào Khu Quản trị', 'Đang xác thực...');
    try {
      const res = await fetch(`${API_BASE}/auth/login`, {
        method: 'POST',
        headers: {
          'Content-Type': 'application/json',
          'X-Correlation-ID': newCorrelationId()
        },
        body: JSON.stringify({ username, password })
      });

      const data = await res.json().catch(() => ({}));

      if (res.status === 401) {
        showAlert(extractErrorMessage(data, 'Tài khoản hoặc mật khẩu Thủ thư không chính xác.'), 'error');
        setFormSubmitting('loginForm', 'loginSubmitBtn', false, 'Đăng nhập vào Khu Quản trị', 'Đang xác thực...');
        if (passInp) {
          passInp.value = '';
          passInp.focus();
        }
        return;
      }

      if (handleCommonHttpErrors(res, data, 'Đăng nhập Thủ thư thất bại')) {
        setFormSubmitting('loginForm', 'loginSubmitBtn', false, 'Đăng nhập vào Khu Quản trị', 'Đang xác thực...');
        return;
      }

      if (!data.token) {
        showAlert('Đăng nhập thất bại: máy chủ không trả về token.', 'error');
        setFormSubmitting('loginForm', 'loginSubmitBtn', false, 'Đăng nhập vào Khu Quản trị', 'Đang xác thực...');
        return;
      }

      const resolvedUser = data.username || username;
      saveStaffSession(data.token, resolvedUser);
      redirectToApp(safeStaffNext);
    } catch {
      showAlert('Không thể kết nối tới Library API. Vui lòng kiểm tra dịch vụ đang chạy rồi thử lại.', 'error');
      setFormSubmitting('loginForm', 'loginSubmitBtn', false, 'Đăng nhập vào Khu Quản trị', 'Đang xác thực...');
    }
  }

  // Áp dụng giao diện Sáng / Tối ngay lập tức tránh chớp màu.
  applyTheme(currentTheme);

  window.addEventListener('DOMContentLoaded', () => {
    const params = new URLSearchParams(window.location.search);
    hasExplicitNext = params.has('next');
    const rawNext = params.get('next');
    safeStaffNext = resolveSafeView(rawNext, 'dashboard');
    const resolvedReader = resolveSafeView(rawNext, 'catalog');
    safeReaderNext = ADMIN_VIEWS.has(resolvedReader) ? 'catalog' : resolvedReader;
    const expired = params.get('expired') === '1';

    const initialMode = resolveInitialMode(params);
    setMode(initialMode, { focus: false, preserveAlert: true });

    if (expired) {
      showAlert('Phiên đăng nhập đã hết hạn, vui lòng đăng nhập lại.', 'warn');
    }

    document.getElementById('loginThemeBtn')?.addEventListener('click', () => {
      const nextTheme = currentTheme === 'dark' ? 'light' : 'dark';
      localStorage.setItem('lib_theme', nextTheme);
      applyTheme(nextTheme);
    });

    document.getElementById('loginModeTabs')?.addEventListener('click', (ev) => {
      const btn = ev.target instanceof Element ? ev.target.closest('[data-login-mode]') : null;
      if (!btn) return;
      const mode = btn.getAttribute('data-login-mode');
      if (mode) setMode(mode, { focus: true });
    });

    document.getElementById('loginHintBox')?.addEventListener('click', (ev) => {
      const btn = ev.target instanceof Element ? ev.target.closest('[data-switch-mode]') : null;
      if (!btn) return;
      const mode = btn.getAttribute('data-switch-mode');
      if (mode) setMode(mode, { focus: true });
    });

    document.querySelectorAll('[data-toggle-password]').forEach(toggleBtn => {
      toggleBtn.addEventListener('click', () => {
        const inputId = toggleBtn.getAttribute('data-toggle-password');
        const passInput = inputId ? document.getElementById(inputId) : null;
        if (!passInput) return;
        const showing = passInput.type === 'text';
        passInput.type = showing ? 'password' : 'text';
        toggleBtn.textContent = showing ? 'Hiện' : 'Ẩn';
        toggleBtn.setAttribute('aria-label', showing ? 'Hiện mật khẩu' : 'Ẩn mật khẩu');
        toggleBtn.setAttribute('aria-pressed', showing ? 'false' : 'true');
        passInput.focus();
      });
    });

    document.getElementById('readerLoginForm')?.addEventListener('submit', handleReaderLoginSubmit);
    document.getElementById('readerRegisterForm')?.addEventListener('submit', handleReaderRegisterSubmit);
    document.getElementById('loginForm')?.addEventListener('submit', handleStaffSubmit);

    const safetyTimer = setTimeout(hidePreloader, 2200);
    checkExistingSession(expired).finally(() => {
      clearTimeout(safetyTimer);
      hidePreloader();
      const focusEl = document.getElementById(MODE_META[activeMode]?.focusId || 'readerEmail');
      if (focusEl && !focusEl.disabled) {
        setTimeout(() => focusEl.focus(), 60);
      }
    });
  });
})();
