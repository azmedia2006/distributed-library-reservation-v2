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

  function resolveSafeNext(raw) {
    const cleaned = String(raw || '').trim().toLowerCase();
    const normalized = cleaned === 'lab' ? 'labs' : cleaned;
    return Object.prototype.hasOwnProperty.call(VIEW_LABELS, normalized) ? normalized : 'dashboard';
  }

  function newCorrelationId() {
    if (globalThis.crypto && typeof globalThis.crypto.randomUUID === 'function') {
      return `login-${globalThis.crypto.randomUUID().slice(0, 12)}`;
    }
    return `login-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 8)}`;
  }

  function extractErrorMessage(data, fallback) {
    if (!data || typeof data !== 'object') return fallback;
    return data.message || data.detail || data.title || fallback;
  }

  let currentTheme = localStorage.getItem('lib_theme') === 'dark' ? 'dark' : 'light';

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

  const loaderStartMs = performance.now();
  let preloaderHidden = false;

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
    const wait = Math.max(0, 260 - (performance.now() - loaderStartMs));
    setTimeout(() => {
      finishTopLoader();
      if (!el) return;
      el.classList.add('is-hidden');
      setTimeout(() => {
        if (preloaderHidden) el.style.display = 'none';
      }, 360);
    }, wait);
  }

  function redirectToApp(safeNext) {
    const top = document.getElementById('topLoader');
    if (top) {
      top.classList.remove('is-done');
      top.classList.add('is-active');
    }
    window.location.replace(`/?view=${encodeURIComponent(safeNext)}`);
  }

  async function checkExistingSession(safeNext, alreadyExpired) {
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
        redirectToApp(safeNext);
        return;
      }

      if (res.status === 401) {
        clearStoredStaff();
        if (!alreadyExpired) {
          showAlert('Phiên đăng nhập đã hết hạn, vui lòng đăng nhập lại.', 'warn');
        }
      }
    } catch {
      // Giữ form đăng nhập để người dùng có thể thử lại khi API sẵn sàng.
    }
  }

  function setSubmitting(submitting) {
    const btn = document.getElementById('loginSubmitBtn');
    const userInp = document.getElementById('loginUsername');
    const passInp = document.getElementById('loginPassword');
    const top = document.getElementById('topLoader');
    if (btn) {
      btn.disabled = submitting;
      btn.classList.toggle('is-loading', submitting);
      btn.textContent = submitting ? 'Đang xác thực...' : 'Đăng nhập vào Khu Quản trị';
    }
    if (top) {
      if (submitting) {
        top.classList.remove('is-done');
        top.classList.add('is-active');
      } else {
        finishTopLoader();
      }
    }
    if (userInp) userInp.disabled = submitting;
    if (passInp) passInp.disabled = submitting;
  }

  async function handleSubmit(ev, safeNext) {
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

    setSubmitting(true);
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
        setSubmitting(false);
        if (passInp) {
          passInp.value = '';
          passInp.focus();
        }
        return;
      }

      if (res.status === 429) {
        const retryAfter = res.headers.get('Retry-After');
        const waitText = retryAfter ? ` Vui lòng thử lại sau ${retryAfter} giây.` : '';
        showAlert(
          `${extractErrorMessage(data, 'Bạn đã thử đăng nhập quá nhiều lần (HTTP 429).')}${waitText}`,
          'warn'
        );
        setSubmitting(false);
        return;
      }

      if (res.status === 502 || res.status === 503 || res.status === 504) {
        showAlert(
          extractErrorMessage(data, `Library API hiện chưa sẵn sàng (HTTP ${res.status}). Vui lòng kiểm tra dịch vụ backend và thử lại.`),
          'error'
        );
        setSubmitting(false);
        return;
      }

      if (!res.ok || !data.token) {
        showAlert(extractErrorMessage(data, `Đăng nhập thất bại (HTTP ${res.status}).`), 'error');
        setSubmitting(false);
        return;
      }

      const resolvedUser = data.username || username;
      localStorage.setItem('lib_staff_token', data.token);
      localStorage.setItem('lib_staff_name', resolvedUser);
      localStorage.setItem('lib_staff_user', resolvedUser);
      redirectToApp(safeNext);
    } catch {
      showAlert('Không thể kết nối tới Library API. Vui lòng kiểm tra dịch vụ đang chạy rồi thử lại.', 'error');
      setSubmitting(false);
    }
  }

  // Áp dụng giao diện Sáng / Tối ngay lập tức tránh chớp màu.
  applyTheme(currentTheme);

  window.addEventListener('DOMContentLoaded', () => {
    const params = new URLSearchParams(window.location.search);
    const hasExplicitNext = params.has('next');
    const safeNext = resolveSafeNext(params.get('next'));
    const expired = params.get('expired') === '1';

    const badge = document.getElementById('loginTargetBadge');
    if (badge) {
      badge.textContent = hasExplicitNext
        ? `Mở sau đăng nhập: ${VIEW_LABELS[safeNext]}`
        : 'Khu Quản trị Thủ thư';
    }

    if (expired) {
      showAlert('Phiên đăng nhập đã hết hạn, vui lòng đăng nhập lại.', 'warn');
    }

    document.getElementById('loginThemeBtn')?.addEventListener('click', () => {
      const nextTheme = currentTheme === 'dark' ? 'light' : 'dark';
      localStorage.setItem('lib_theme', nextTheme);
      applyTheme(nextTheme);
    });

    const toggleBtn = document.getElementById('togglePasswordBtn');
    const passInput = document.getElementById('loginPassword');
    toggleBtn?.addEventListener('click', () => {
      if (!passInput) return;
      const showing = passInput.type === 'text';
      passInput.type = showing ? 'password' : 'text';
      toggleBtn.textContent = showing ? 'Hiện' : 'Ẩn';
      toggleBtn.setAttribute('aria-label', showing ? 'Hiện mật khẩu' : 'Ẩn mật khẩu');
      toggleBtn.setAttribute('aria-pressed', showing ? 'false' : 'true');
      passInput.focus();
    });

    document.getElementById('loginForm')?.addEventListener('submit', (ev) => {
      handleSubmit(ev, safeNext);
    });

    const safetyTimer = setTimeout(hidePreloader, 2200);
    checkExistingSession(safeNext, expired).finally(() => {
      clearTimeout(safetyTimer);
      hidePreloader();
    });
  });
})();
