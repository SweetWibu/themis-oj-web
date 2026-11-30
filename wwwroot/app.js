const state = {
  user: null,
  problems: [],
  selectedProblemCode: null,
  latestSubmission: null,
  activeTab: 'problems',
  eventSource: null,
  lbDebounceTimer: null,
};

const $ = (sel) => document.querySelector(sel);
const $$ = (sel) => Array.from(document.querySelectorAll(sel));

function esc(str) {
  return String(str ?? '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
}

function fmtTime(iso) {
  if (!iso) return '-';
  const d = new Date(iso);
  return d.toLocaleString('vi-VN', { hour12: false });
}

function toast(msg) {
  const el = $('#toast');
  el.textContent = msg;
  el.classList.remove('hidden');
  clearTimeout(toast._t);
  toast._t = setTimeout(() => el.classList.add('hidden'), 3200);
}

async function api(url, options = {}) {
  const res = await fetch(url, {
    cache: 'no-store',
    headers: { 'Content-Type': 'application/json', ...(options.headers || {}) },
    ...options,
  });
  const text = await res.text();
  let data = null;
  try { data = text ? JSON.parse(text) : null; } catch { data = { raw: text }; }
  if (!res.ok) {
    throw new Error(data?.error || `Lỗi ${res.status}`);
  }
  return data;
}

// ==================== INIT & AUTH ====================

async function init() {
  await loadContestInfo();
  try {
    const me = await api('/api/auth/me');
    onLoggedIn(me);
  } catch {
    showLogin();
  }
  bindEvents();
}

async function loadContestInfo() {
  try {
    const info = await api('/api/contest-info');
    $('#login-contest-title').textContent = info.contestTitle;
    $('#nav-contest-title').textContent = info.contestTitle;

    const radminText = info.radminIps?.length
      ? `Radmin VPN: ${info.radminIps[0]}:${info.port}`
      : `Chỉ mạng Radmin VPN / Localhost`;
    $('#login-network-info').textContent = info.enforceRadminOnly
      ? `🔒 Bảo mật Radmin VPN đang bật (${radminText})`
      : `🌐 Đang mở truy cập (${radminText})`;
    $('#nav-radmin-badge').textContent = info.radminIps?.length
      ? `Radmin: ${info.radminIps[0]}:${info.port}`
      : `Localhost:${info.port}`;
  } catch {
    $('#login-network-info').textContent = 'Không kết nối được máy chủ.';
  }
}

function showLogin() {
  state.user = null;
  stopTimers();
  $('#app-view').classList.add('hidden');
  $('#login-view').classList.remove('hidden');
}

function onLoggedIn(user) {
  state.user = user;
  $('#login-view').classList.add('hidden');
  $('#app-view').classList.remove('hidden');
  $('#nav-user-label').textContent = `${user.fullName} (${user.username})`;

  if (user.role === 'Admin') {
    $('#nav-admin-tab').classList.remove('hidden');
  } else {
    $('#nav-admin-tab').classList.add('hidden');
  }

  switchTab('problems');
  loadProblems();
  connectRealtimeEvents();
}

function stopTimers() {
  if (state.eventSource) {
    state.eventSource.close();
    state.eventSource = null;
  }
  clearTimeout(state.lbDebounceTimer);
}

function connectRealtimeEvents() {
  if (state.eventSource) {
    state.eventSource.close();
  }
  const es = new EventSource('/api/events');
  state.eventSource = es;
  let hasConnectedOnce = false;

  es.addEventListener('connected', () => {
    if (hasConnectedOnce) {
      loadProblems();
      if (state.selectedProblemCode) loadLatestSubmission(state.selectedProblemCode);
      if (state.activeTab === 'leaderboard') loadLeaderboard();
    }
    hasConnectedOnce = true;
  });

  es.addEventListener('judge-updated', (e) => {
    let payload = {};
    try { payload = JSON.parse(e.data || '{}'); } catch { }

    const isMyUpdate = !payload.username ||
      payload.username.toLowerCase() === state.user?.username?.toLowerCase();

    if (isMyUpdate) {
      loadProblems();
      if (state.selectedProblemCode &&
          (payload.bulk || !payload.problemCode || payload.problemCode.toLowerCase() === state.selectedProblemCode.toLowerCase())) {
        loadLatestSubmission(state.selectedProblemCode);
      }
    }

    if (state.activeTab === 'leaderboard' && $('#lb-auto-refresh').checked) {
      clearTimeout(state.lbDebounceTimer);
      state.lbDebounceTimer = setTimeout(loadLeaderboard, 250);
    }
  });

  es.addEventListener('submission-updated', () => {
    if (state.activeTab === 'leaderboard' && $('#lb-auto-refresh').checked) {
      clearTimeout(state.lbDebounceTimer);
      state.lbDebounceTimer = setTimeout(loadLeaderboard, 250);
    }
  });

  es.addEventListener('problems-updated', () => {
    loadProblems();
    if (state.activeTab === 'leaderboard') {
      loadLeaderboard();
    }
  });
}

function switchTab(tabName) {
  state.activeTab = tabName;
  $$('.nav-tab').forEach((b) => b.classList.toggle('active', b.dataset.tab === tabName));
  $$('.tab-panel').forEach((p) => p.classList.toggle('hidden', p.id !== `tab-${tabName}`));

  if (tabName === 'leaderboard') {
    loadLeaderboard();
  }

  if (tabName === 'admin' && state.user?.role === 'Admin') {
    loadAdminUsers();
    loadAdminProblems();
    loadAdminThemis();
    loadAccessLogs();
  }
}

// ==================== PROBLEMS & SUBMIT ====================

async function loadProblems() {
  try {
    state.problems = await api('/api/problems');
    renderProblemList();
    if (!state.selectedProblemCode && state.problems.length > 0) {
      selectProblem(state.problems[0].code);
    } else if (state.selectedProblemCode) {
      const stillExists = state.problems.find((p) => p.code === state.selectedProblemCode);
      if (stillExists) renderProblemHeader(stillExists);
    }
  } catch (e) {
    toast(e.message);
  }
}

function renderProblemList() {
  const container = $('#problem-list');
  if (state.problems.length === 0) {
    container.innerHTML = '<div class="muted">Chưa có bài tập nào.</div>';
    return;
  }

  container.innerHTML = state.problems.map((p) => {
    const active = p.code === state.selectedProblemCode ? 'active' : '';
    const sub = p.myLatest;
    let badgeHtml = '<span class="muted small">Chưa nộp</span>';
    if (sub) {
      const scoreTxt = sub.score !== null && sub.score !== undefined ? sub.score : '...';
      badgeHtml = `<span class="status-badge status-${esc(sub.status)}">${esc(sub.status)} (${scoreTxt})</span>`;
    }
    return `
      <button class="problem-item ${active}" data-code="${esc(p.code)}">
        <div>
          <div class="problem-item-title">${esc(p.code)}</div>
          <div class="problem-item-sub">${esc(p.title)}</div>
        </div>
        ${badgeHtml}
      </button>
    `;
  }).join('');

  container.querySelectorAll('.problem-item').forEach((btn) => {
    btn.addEventListener('click', () => selectProblem(btn.dataset.code));
  });
}

function selectProblem(code) {
  state.selectedProblemCode = code;
  renderProblemList();
  const prob = state.problems.find((p) => p.code === code);
  if (!prob) return;

  $('#problem-empty').classList.add('hidden');
  $('#problem-detail').classList.remove('hidden');
  renderProblemHeader(prob);
  loadLatestSubmission(code);
}

function renderProblemHeader(prob) {
  $('#prob-code-badge').textContent = prob.code;
  $('#prob-title').textContent = prob.title;
  $('#prob-score-limit').textContent = `Điểm tối đa: ${prob.maxScore}`;
  $('#prob-time-limit').textContent = `Thời gian: ${prob.timeLimitSec}s`;
  $('#prob-mem-limit').textContent = `Bộ nhớ: ${prob.memoryLimitMb} MB`;

  const testPill = $('#prob-test-count');
  if (prob.testCount > 0) {
    testPill.textContent = `${prob.testCount} test`;
    testPill.classList.remove('hidden');
  } else {
    testPill.classList.add('hidden');
  }

  const stmtBtn = $('#prob-stmt-file');
  if (prob.hasStatementFile) {
    stmtBtn.href = `/api/problems/${encodeURIComponent(prob.code)}/statement-file`;
    stmtBtn.classList.remove('hidden');
  } else {
    stmtBtn.classList.add('hidden');
  }

  $('#prob-statement').textContent = prob.Statement || prob.statement || '(Chưa có nội dung đề bài)';
}

function renderLatestSubmission(data) {
  if (!data || !data.exists) {
    state.latestSubmission = null;
    $('#latest-empty').classList.remove('hidden');
    $('#latest-box').classList.add('hidden');
    $('#btn-load-latest').classList.add('hidden');
    $('#btn-copy-latest').classList.add('hidden');
    return;
  }

  state.latestSubmission = data;
  $('#latest-empty').classList.add('hidden');
  $('#latest-box').classList.remove('hidden');
  $('#btn-load-latest').classList.remove('hidden');
  $('#btn-copy-latest').classList.remove('hidden');

  const badge = $('#latest-status-badge');
  badge.className = `status-badge status-${data.status}`;
  badge.textContent = data.status === 'Pending' ? 'Đang chờ Themis chấm...' : data.status;

  $('#latest-score').textContent = data.score !== null && data.score !== undefined ? data.score : '-';
  $('#latest-lang').textContent = data.language?.toUpperCase() || '-';
  $('#latest-submitted-at').textContent = fmtTime(data.submittedAt);
  $('#latest-judged-at').textContent = fmtTime(data.judgedAt);
  $('#latest-code-view').textContent = data.code || '';
  $('#latest-log-view').textContent = data.judgeLog || '(Chưa có log)';
}

async function loadLatestSubmission(code) {
  try {
    const data = await api(`/api/problems/${encodeURIComponent(code)}/latest`);
    renderLatestSubmission(data);
  } catch (e) {
    toast(e.message);
  }
}

async function submitCode() {
  if (!state.selectedProblemCode) return;
  const code = $('#submit-code').value;
  const language = $('#submit-lang').value;
  if (!code.trim()) {
    toast('Vui lòng nhập hoặc chọn file mã nguồn.');
    return;
  }

  const btn = $('#btn-submit-code');
  btn.disabled = true;
  $('#submit-feedback').textContent = 'Đang gửi bài cho Themis...';

  try {
    const res = await api('/api/submit', {
      method: 'POST',
      body: JSON.stringify({
        problemCode: state.selectedProblemCode,
        language,
        code,
      }),
    });
    $('#submit-feedback').textContent = 'Đã nộp thành công! Đang chờ Themis chấm...';
    toast('Đã nộp bài thành công!');

    // Update UI immediately from POST response (no extra GET needed)
    renderLatestSubmission(res);
    const prob = state.problems.find((p) => p.code === state.selectedProblemCode);
    if (prob) {
      prob.myLatest = {
        language: res.language,
        status: res.status,
        score: res.score,
        submittedAt: res.submittedAt,
        judgedAt: res.judgedAt,
      };
      renderProblemList();
    }
  } catch (e) {
    $('#submit-feedback').textContent = e.message;
    toast(e.message);
  } finally {
    btn.disabled = false;
  }
}

// ==================== LEADERBOARD ====================

function startLeaderboardTimer() {
  // Real-time updates are pushed via SSE (/api/events); no polling interval needed.
}

async function loadLeaderboard() {
  try {
    const [lb, info] = await Promise.all([
      api('/api/leaderboard'),
      api('/api/contest-info'),
    ]);

    $('#lb-sync-info').textContent = info.lastSyncMessage || 'Đồng bộ tự động từ Themis';
    const thead = $('#lb-table thead');
    const tbody = $('#lb-table tbody');

    thead.innerHTML = `
      <tr>
        <th class="center">#</th>
        <th>Tài khoản</th>
        <th>Họ và tên</th>
        <th class="center">Tổng điểm</th>
        <th class="center">AC</th>
        ${lb.problems.map((p) => `<th class="center" title="${esc(p.title)}">${esc(p.code)}<div class="small muted">/${p.maxScore}</div></th>`).join('')}
      </tr>
    `;

    if (lb.rows.length === 0) {
      tbody.innerHTML = `<tr><td colspan="${5 + lb.problems.length}" class="center muted">Chưa có dữ liệu thí sinh.</td></tr>`;
      return;
    }

    tbody.innerHTML = lb.rows.map((r) => {
      const cells = lb.problems.map((p) => {
        const c = r.scores?.[p.code];
        if (!c) return '<td class="center muted">-</td>';
        if (c.status === 'Pending') return '<td class="center cell-pending">...</td>';
        const val = c.score !== null && c.score !== undefined ? c.score : 0;
        let cls = 'cell-zero';
        if (c.status === 'AC') cls = 'cell-ac';
        else if (c.status === 'Partial' || val > 0) cls = 'cell-partial';
        return `<td class="center ${cls}" title="${esc(c.status)}">${val}</td>`;
      }).join('');

      return `
        <tr>
          <td class="center"><strong>${r.rank}</strong></td>
          <td><code>${esc(r.username)}</code></td>
          <td>${esc(r.fullName)}</td>
          <td class="center"><strong>${r.totalScore}</strong></td>
          <td class="center">${r.acCount}</td>
          ${cells}
        </tr>
      `;
    }).join('');
  } catch (e) {
    toast(e.message);
  }
}

// ==================== ADMIN ====================

async function loadAdminUsers() {
  try {
    const users = await api('/api/admin/users');
    $('#admin-users-tbody').innerHTML = users.map((u) => `
      <tr>
        <td><code>${esc(u.username)}</code></td>
        <td>${esc(u.fullName)}</td>
        <td>${u.role === 'Admin' ? '<span class="badge badge-info">Admin</span>' : 'Thí sinh'}</td>
        <td>${u.isActive ? '<span class="status-badge status-AC">Hoạt động</span>' : '<span class="status-badge status-WA">Đã khóa</span>'}</td>
        <td class="muted">${fmtTime(u.lastLoginAt)}</td>
        <td>
          <button class="btn btn-outline btn-xs" onclick="adminResetPw('${u.id}', '${esc(u.username)}')">Đổi MK</button>
          <button class="btn btn-outline btn-xs" onclick="adminToggleActive('${u.id}', ${!u.isActive})">${u.isActive ? 'Khóa' : 'Mở'}</button>
          <button class="btn btn-danger btn-xs" onclick="adminDeleteUser('${u.id}', '${esc(u.username)}')">Xóa</button>
        </td>
      </tr>
    `).join('');
  } catch (e) {
    toast(e.message);
  }
}

window.adminResetPw = async (id, username) => {
  const pw = prompt(`Nhập mật khẩu mới cho tài khoản "${username}":`);
  if (!pw) return;
  try {
    await api(`/api/admin/users/${id}`, { method: 'PUT', body: JSON.stringify({ newPassword: pw }) });
    toast(`Đã đổi mật khẩu cho ${username}`);
  } catch (e) { toast(e.message); }
};

window.adminToggleActive = async (id, active) => {
  try {
    await api(`/api/admin/users/${id}`, { method: 'PUT', body: JSON.stringify({ isActive: active }) });
    loadAdminUsers();
  } catch (e) { toast(e.message); }
};

window.adminDeleteUser = async (id, username) => {
  if (!confirm(`Xóa tài khoản "${username}"?`)) return;
  try {
    await api(`/api/admin/users/${id}`, { method: 'DELETE' });
    toast(`Đã xóa ${username}`);
    loadAdminUsers();
  } catch (e) { toast(e.message); }
};

async function loadAdminProblems() {
  try {
    const probs = await api('/api/problems');
    $('#admin-problems-tbody').innerHTML = probs.map((p) => `
      <tr>
        <td>${p.order}</td>
        <td><code>${esc(p.code)}</code></td>
        <td>${esc(p.title)}</td>
        <td>${p.maxScore}</td>
        <td class="muted">${p.timeLimitSec}s / ${p.memoryLimitMb}MB</td>
        <td>
          <button class="btn btn-outline btn-xs" onclick="adminEditProblem('${esc(p.code)}')">Sửa</button>
          <button class="btn btn-danger btn-xs" onclick="adminDeleteProblem('${esc(p.code)}')">Xóa</button>
        </td>
      </tr>
    `).join('');
  } catch (e) { toast(e.message); }
}

window.adminEditProblem = (code) => {
  const p = state.problems.find((x) => x.code === code);
  if (!p) return;
  $('#edit-prob-code').value = p.code;
  $('#edit-prob-title').value = p.title;
  $('#edit-prob-maxscore').value = p.maxScore;
  $('#edit-prob-order').value = p.order;
  $('#edit-prob-time').value = p.timeLimitSec;
  $('#edit-prob-mem').value = p.memoryLimitMb;
  $('#edit-prob-stmt').value = p.statement || '';
};

window.adminDeleteProblem = async (code) => {
  if (!confirm(`Xóa bài tập "${code}"?`)) return;
  try {
    await api(`/api/admin/problems/${encodeURIComponent(code)}`, { method: 'DELETE' });
    await loadProblems();
    loadAdminProblems();
    toast(`Đã xóa bài ${code}`);
  } catch (e) { toast(e.message); }
};

function setDirStatus(elId, exists) {
  const el = $(elId);
  if (!el) return;
  el.textContent = exists ? '✓ Đã kết nối' : '✕ Chưa tồn tại';
  el.className = `dir-status ${exists ? 'dir-ok' : 'dir-missing'}`;
}

async function loadAdminThemis() {
  try {
    const s = await api('/api/admin/themis');
    $('#cfg-contest-title').value = s.contestTitle || '';
    $('#cfg-submissions-dir').value = s.submissionsDir || '';
    $('#cfg-logs-dir').value = s.logsDir || '';
    $('#cfg-tasks-dir').value = s.tasksDir || '';
    $('#cfg-naming-mode').value = s.namingMode || 'BracketPrefix';
    $('#cfg-sync-interval').value = s.syncIntervalSeconds || 30;
    $('#cfg-sync-status').textContent = s.lastSyncMessage || '';

    setDirStatus('#status-sub-dir', s.submissionsDirExists);
    setDirStatus('#status-tasks-dir', s.tasksDirExists);
    setDirStatus('#status-logs-dir', s.logsDirExists);
  } catch (e) { toast(e.message); }
}

// ==================== DIRECTORY PICKER ====================
const dirPicker = {
  targetInputId: null,
  currentPath: '',
  parentPath: null,
};

async function openDirPicker(targetInputId) {
  dirPicker.targetInputId = targetInputId;
  const initialVal = $(`#${targetInputId}`)?.value?.trim() || '';
  $('#dir-picker-modal').classList.remove('hidden');
  await browseDir(initialVal);
}

async function browseDir(path) {
  try {
    const data = await api(`/api/admin/browse-dirs?path=${encodeURIComponent(path || '')}`);
    dirPicker.currentPath = data.current || '';
    dirPicker.parentPath = data.parent || null;
    $('#dir-current-path').textContent = dirPicker.currentPath || 'Danh sách ổ đĩa trên máy chủ';
    $('#btn-dir-up').disabled = !dirPicker.currentPath;

    const list = $('#dir-list');
    if (!data.dirs || data.dirs.length === 0) {
      list.innerHTML = '<div class="muted" style="padding:10px">(Thư mục trống)</div>';
      return;
    }

    list.innerHTML = data.dirs.map((d) => `
      <button type="button" class="dir-item" data-path="${esc(d.fullPath)}">
        <span>📁</span>
        <span>${esc(d.name)}</span>
      </button>
    `).join('');

    list.querySelectorAll('.dir-item').forEach((btn) => {
      btn.addEventListener('click', () => browseDir(btn.dataset.path));
    });
  } catch {
    if (path) {
      await browseDir('');
    }
  }
}

async function loadAccessLogs() {
  try {
    const logs = await api('/api/admin/access-logs');
    $('#admin-access-logs-tbody').innerHTML = logs.map((l) => `
      <tr>
        <td class="muted">${fmtTime(l.timestamp)}</td>
        <td><code>${esc(l.ip)}</code></td>
        <td>${esc(l.username)}</td>
        <td>${l.allowed ? '<span class="status-badge status-AC">Cho phép</span>' : '<span class="status-badge status-WA">Chặn</span>'}</td>
      </tr>
    `).join('');
  } catch { }
}

// ==================== EVENTS ====================

function bindEvents() {
  $('#login-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    $('#login-error').classList.add('hidden');
    try {
      const user = await api('/api/auth/login', {
        method: 'POST',
        body: JSON.stringify({
          username: $('#login-username').value,
          password: $('#login-password').value,
        }),
      });
      onLoggedIn(user);
    } catch (err) {
      $('#login-error').textContent = err.message;
      $('#login-error').classList.remove('hidden');
    }
  });

  $('#btn-logout').addEventListener('click', async () => {
    await api('/api/auth/logout', { method: 'POST' });
    showLogin();
  });

  $$('.nav-tab').forEach((btn) => {
    btn.addEventListener('click', () => switchTab(btn.dataset.tab));
  });

  $$('.admin-subtab').forEach((btn) => {
    btn.addEventListener('click', () => {
      $$('.admin-subtab').forEach((b) => b.classList.toggle('active', b === btn));
      $$('.admin-panel').forEach((p) => p.classList.toggle('hidden', p.id !== `admin-subtab-${btn.dataset.subtab}`));
    });
  });

  // Tab key inside code editor
  $('#submit-code').addEventListener('keydown', (e) => {
    if (e.key === 'Tab') {
      e.preventDefault();
      const el = e.target;
      const start = el.selectionStart;
      const end = el.selectionEnd;
      el.value = el.value.substring(0, start) + '    ' + el.value.substring(end);
      el.selectionStart = el.selectionEnd = start + 4;
    }
  });

  // File upload into code editor
  $('#submit-file').addEventListener('change', (e) => {
    const file = e.target.files?.[0];
    if (!file) return;
    const ext = file.name.split('.').pop()?.toLowerCase();
    if (['cpp', 'c', 'py', 'pas', 'java'].includes(ext)) {
      $('#submit-lang').value = ext;
    }
    const reader = new FileReader();
    reader.onload = () => {
      $('#submit-code').value = reader.result;
      toast(`Đã nạp file ${file.name}`);
    };
    reader.readAsText(file);
    e.target.value = '';
  });

  $('#btn-submit-code').addEventListener('click', submitCode);
  $('#btn-refresh-problems').addEventListener('click', loadProblems);
  $('#btn-refresh-latest').addEventListener('click', () => {
    if (state.selectedProblemCode) loadLatestSubmission(state.selectedProblemCode);
  });

  $('#btn-load-latest').addEventListener('click', () => {
    if (!state.latestSubmission) return;
    $('#submit-code').value = state.latestSubmission.code || '';
    if (['cpp', 'c', 'py', 'pas', 'java'].includes(state.latestSubmission.language)) {
      $('#submit-lang').value = state.latestSubmission.language;
    }
    toast('Đã nạp code gần nhất vào khung soạn thảo.');
  });

  $('#btn-copy-latest').addEventListener('click', async () => {
    if (!state.latestSubmission?.code) return;
    await navigator.clipboard.writeText(state.latestSubmission.code);
    toast('Đã sao chép mã nguồn!');
  });

  $('#btn-refresh-lb').addEventListener('click', loadLeaderboard);
  $('#lb-auto-refresh').addEventListener('change', startLeaderboardTimer);

  // Change password modal
  $('#btn-change-pw').addEventListener('click', () => {
    $('#cpw-msg').textContent = '';
    $('#change-pw-form').reset();
    $('#pw-modal').classList.remove('hidden');
  });
  $('#btn-close-pw-modal').addEventListener('click', () => $('#pw-modal').classList.add('hidden'));
  $('#change-pw-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    try {
      await api('/api/auth/change-password', {
        method: 'POST',
        body: JSON.stringify({
          currentPassword: $('#cpw-current').value,
          newPassword: $('#cpw-new').value,
        }),
      });
      $('#pw-modal').classList.add('hidden');
      toast('Đã đổi mật khẩu thành công!');
    } catch (err) {
      $('#cpw-msg').textContent = err.message;
    }
  });

  // Admin: Create user
  $('#admin-create-user-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    try {
      await api('/api/admin/users', {
        method: 'POST',
        body: JSON.stringify({
          username: $('#new-user-name').value,
          fullName: $('#new-user-fullname').value,
          password: $('#new-user-pw').value,
          role: $('#new-user-role').value,
        }),
      });
      e.target.reset();
      toast('Đã tạo tài khoản!');
      loadAdminUsers();
    } catch (err) { toast(err.message); }
  });

  $('#btn-bulk-users').addEventListener('click', async () => {
    try {
      const res = await api('/api/admin/users/bulk', {
        method: 'POST',
        body: JSON.stringify({ lines: $('#bulk-users-input').value }),
      });
      $('#bulk-users-result').textContent = `Đã tạo ${res.created} tài khoản. ${res.errors.length ? 'Lỗi: ' + res.errors.join('; ') : ''}`;
      loadAdminUsers();
    } catch (err) { toast(err.message); }
  });

  $('#btn-refresh-users').addEventListener('click', loadAdminUsers);

  // Admin: Problem form
  $('#admin-problem-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    try {
      await api('/api/admin/problems', {
        method: 'POST',
        body: JSON.stringify({
          code: $('#edit-prob-code').value,
          title: $('#edit-prob-title').value,
          maxScore: parseFloat($('#edit-prob-maxscore').value) || 10,
          order: parseInt($('#edit-prob-order').value, 10) || 1,
          timeLimitSec: parseFloat($('#edit-prob-time').value) || 1,
          memoryLimitMb: parseInt($('#edit-prob-mem').value, 10) || 256,
          statement: $('#edit-prob-stmt').value,
        }),
      });
      toast('Đã lưu bài tập!');
      await loadProblems();
      loadAdminProblems();
    } catch (err) { toast(err.message); }
  });

  $('#btn-scan-tasks').addEventListener('click', async () => {
    try {
      const res = await api('/api/admin/themis/scan-tasks', { method: 'POST' });
      toast(`Đã quét ${res.discovered.length} thư mục, thêm mới ${res.added} bài.`);
      await loadProblems();
      loadAdminProblems();
    } catch (err) { toast(err.message); }
  });

  // Admin: Themis settings & sync
  $('#admin-themis-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    try {
      const res = await api('/api/admin/themis', {
        method: 'PUT',
        body: JSON.stringify({
          contestTitle: $('#cfg-contest-title').value,
          submissionsDir: $('#cfg-submissions-dir').value,
          logsDir: $('#cfg-logs-dir').value,
          tasksDir: $('#cfg-tasks-dir').value,
          namingMode: $('#cfg-naming-mode').value,
          syncIntervalSeconds: parseInt($('#cfg-sync-interval').value, 10) || 30,
        }),
      });
      toast(`Đã lưu cấu hình! Quét thấy ${res.discoveredProblems} bài trong TasksDir (thêm mới ${res.addedProblems}).`);
      await loadAdminThemis();
      await loadContestInfo();
      await loadProblems();
      await loadAdminProblems();
    } catch (err) { toast(err.message); }
  });

  // Directory picker events
  $$('.btn-pick-dir').forEach((btn) => {
    btn.addEventListener('click', () => openDirPicker(btn.dataset.target));
  });
  $('#btn-dir-up').addEventListener('click', () => browseDir(dirPicker.parentPath || ''));
  $('#btn-close-dir-modal').addEventListener('click', () => $('#dir-picker-modal').classList.add('hidden'));
  $('#btn-cancel-dir').addEventListener('click', () => $('#dir-picker-modal').classList.add('hidden'));
  $('#btn-select-this-dir').addEventListener('click', () => {
    if (dirPicker.targetInputId && dirPicker.currentPath) {
      $(`#${dirPicker.targetInputId}`).value = dirPicker.currentPath;
    }
    $('#dir-picker-modal').classList.add('hidden');
  });

  $('#btn-sync-now').addEventListener('click', async () => {
    try {
      const res = await api('/api/admin/themis/sync', { method: 'POST' });
      $('#cfg-sync-status').textContent = res.message;
      toast(res.message);
      await loadProblems();
      if (state.selectedProblemCode) await loadLatestSubmission(state.selectedProblemCode);
    } catch (err) { toast(err.message); }
  });

  $('#btn-refresh-logs').addEventListener('click', loadAccessLogs);

  $('#btn-reset-submissions').addEventListener('click', async () => {
    if (!confirm('Bạn có chắc muốn XÓA TOÀN BỘ bài đã nộp, reset Bảng xếp hạng và dọn sạch file bài nộp/log trong thư mục Themis? (Tài khoản, bài tập và test vẫn giữ nguyên)')) return;
    try {
      const res = await api('/api/admin/reset/submissions', { method: 'POST' });
      toast(`Đã xóa ${res.cleared} bài nộp trên Web và dọn ${res.deletedFiles} file trong thư mục Themis!`);
      await loadProblems();
      if (state.selectedProblemCode) await loadLatestSubmission(state.selectedProblemCode);
    } catch (err) { toast(err.message); }
  });

  const handleResetProblems = async () => {
    if (!confirm('Bạn có chắc muốn XÓA TẤT CẢ bài tập khỏi Web OJ?')) return;
    try {
      const res = await api('/api/admin/reset/problems', { method: 'POST' });
      state.selectedProblemCode = null;
      $('#problem-detail').classList.add('hidden');
      $('#problem-empty').classList.remove('hidden');
      toast(`Đã xóa ${res.cleared} bài tập!`);
      await loadProblems();
      await loadAdminProblems();
    } catch (err) { toast(err.message); }
  };

  $('#btn-reset-problems').addEventListener('click', handleResetProblems);
  $('#btn-reset-problems-list').addEventListener('click', handleResetProblems);
}

init();
