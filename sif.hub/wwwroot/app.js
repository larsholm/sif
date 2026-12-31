// All text from sessions is added as text nodes, never as HTML.

const $ = id => document.getElementById(id);

function h(tag, props = {}, ...children) {
  const element = Object.assign(document.createElement(tag), props);
  element.append(...children.flat().filter(child => child != null && child !== ''));
  return element;
}

async function api(method, path, body) {
  const response = await fetch(path, {
    method,
    headers: { 'X-Sif': '1', ...(body && { 'Content-Type': 'application/json' }) },
    body: body && JSON.stringify(body)
  });
  if (response.status === 401 && path !== '/api/login') showLogin();
  return response;
}

// ---- State ----

let sessions = [];
let watching = null;   // Key of the open session.
let events = null;
let hiddenAt = 0;
let live = { kind: '', text: '' };
const drafts = new Map();

const current = () => sessions.find(session => session.key === watching);

// ---- Login ----

function showLogin() {
  events?.close();
  events = null;
  $('app').hidden = true;
  $('login').hidden = false;
  $('password').focus();
}

$('login-form').addEventListener('submit', async event => {
  event.preventDefault();
  const button = event.target.querySelector('button');
  button.disabled = true;
  $('login-error').textContent = '';
  try {
    const response = await api('POST', '/api/login', { password: $('password').value });
    if (response.ok) {
      $('password').value = '';
      start();
    } else if (response.status === 429) {
      $('login-error').textContent = `Too many attempts. Try again in ${response.headers.get('Retry-After')} seconds.`;
    } else {
      $('login-error').textContent = 'That password is not right.';
    }
  } catch {
    $('login-error').textContent = 'Could not reach the hub.';
  } finally {
    button.disabled = false;
  }
});

$('logout').addEventListener('click', async () => {
  await api('POST', '/api/logout');
  showLogin();
});

// ---- Events from the hub ----

function connect() {
  events?.close();
  const source = events = new EventSource('/api/events' + (watching ? `?session=${encodeURIComponent(watching)}` : ''));
  source.onopen = () => { $('connection').hidden = true; };
  source.onmessage = event => receive(JSON.parse(event.data));
  source.onerror = async () => {
    if (source !== events) return;
    $('connection').hidden = false;
    // The browser retries dropped connections by itself, but gives up when it is refused.
    if (source.readyState !== EventSource.CLOSED) return;
    try {
      if ((await api('GET', '/api/machines')).status === 401) return;
    } catch { /* The hub is unreachable. */ }
    setTimeout(() => { if (source === events) connect(); }, 3000);
  };
}

function receive(message) {
  switch (message.type) {
    case 'overview':
      sessions = message.sessions;
      $('hub-name').textContent = message.hub;
      renderOverview();
      renderSession();
      break;
    case 'items':
      stickToBottom(() => {
        const transcript = $('transcript');
        while (transcript.childNodes.length > message.keep) transcript.lastChild.remove();
        transcript.append(...message.items.map(renderItem));
      });
      break;
    case 'live':
      live = { kind: message.kind, text: live.text.slice(0, message.start) + message.text };
      stickToBottom(renderLive);
      break;
    case 'gone':
      live = { kind: '', text: '' };
      renderLive();
      break;
  }
}

function stickToBottom(change) {
  const scroller = $('scroller');
  const atBottom = scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight < 80;
  change();
  if (atBottom) scroller.scrollTop = scroller.scrollHeight;
}

// Phones freeze pages in the background; start fresh when one comes back.
document.addEventListener('visibilitychange', () => {
  if (document.hidden) hiddenAt = Date.now();
  else if (events && Date.now() - hiddenAt > 5000) connect();
});

// ---- Overview ----

function status(session) {
  if (!session.online) return ['Offline', 'offline'];
  if (session.approval) return ['Needs approval', 'approval'];
  return session.status === 'working' ? ['Working', 'working'] : ['Waiting for you', 'waiting'];
}

const folder = directory => directory.split(/[\\/]/).filter(Boolean).pop() ?? directory;

function renderOverview() {
  const groups = [
    ['Needs approval', sessions.filter(s => s.online && s.approval)],
    ['Working', sessions.filter(s => s.online && !s.approval && s.status === 'working')],
    ['Waiting for you', sessions.filter(s => s.online && !s.approval && s.status !== 'working')],
    ['Offline', sessions.filter(s => !s.online)]
  ].filter(([, members]) => members.length);

  const approvals = sessions.filter(s => s.online && s.approval).length;
  document.title = (approvals ? `(${approvals}) ` : '') + 'sif hub';

  $('sessions').replaceChildren(...(groups.length
    ? groups.flatMap(([name, members]) => [h('h2', { className: 'group' }, name), ...members.map(renderCard)])
    : [h('div', { className: 'none' },
        h('p', {}, 'No sif sessions are running.'),
        h('p', {}, 'Start sif on a machine that has joined this hub and it shows up here.'))]));
}

function renderCard(session) {
  const [, kind] = status(session);
  const card = h('a', {
    href: `#/s/${session.key}`,
    className: 'card' + (kind === 'approval' ? ' needs-approval' : kind === 'offline' ? ' offline' : '')
  },
    h('strong', {}, session.title),
    h('span', { className: 'where' }, `${folder(session.directory)} on ${session.machine}`),
    h('span', { className: 'last' }, session.approval?.detail ?? session.last ?? ''));
  if (session.key === watching) card.setAttribute('aria-current', 'page');
  return card;
}

// ---- Session ----

let shownApproval = null;

function renderSession() {
  if (!watching) return;
  const session = current();
  const online = session?.online ?? false;
  const working = online && session.status === 'working';
  const [label, kind] = session ? status(session) : ['Ended', 'offline'];

  if (session) {
    $('session-title').textContent = session.title;
    $('session-meta').textContent = [`${session.directory} on ${session.machine}`, session.model].filter(Boolean).join(', ');
  }
  $('session-status').textContent = label;
  $('session-status').className = `status ${kind}`;

  const notice = session?.notice ?? (session?.goal ? `Goal: ${session.goal}` : '');
  $('notice').hidden = !notice;
  $('notice').textContent = notice;

  $('message').disabled = !online;
  $('message').placeholder = !session ? 'This session has ended' : !online ? 'This session is offline'
    : working ? 'Steer the agent' : 'Message, or /goal <condition>';
  $('send').disabled = !online;
  $('send').textContent = working ? 'Send at next step' : 'Send';
  $('interrupt').hidden = !working;
  $('stop').hidden = !working;
  renderApproval(online ? session.approval : null);
}

function renderApproval(approval) {
  if (approval?.id === shownApproval) return;
  shownApproval = approval?.id ?? null;
  $('approval').hidden = !approval;
  if (!approval) return;

  const buttons = approval.choices.map(choice => h('button', {
    type: 'button',
    className: choice === 'Allow once' ? 'primary' : '',
    onclick: async () => {
      buttons.forEach(button => { button.disabled = true; });
      if (!await send({ type: 'approve', approvalId: approval.id, choice }))
        buttons.forEach(button => { button.disabled = false; });
    }
  }, choice));

  $('approval').replaceChildren(
    h('strong', { id: 'approval-title' }, approval.title),
    ...approval.warnings.map(warning => h('p', { className: 'warning' }, warning)),
    h('pre', {}, approval.detail),
    h('div', { className: 'actions' }, buttons));
}

async function send(command) {
  let error = 'Could not reach the hub.';
  try {
    const response = await api('POST', `/api/sessions/${encodeURIComponent(watching)}/command`, command);
    if (response.ok) return true;
    error = response.status === 409 ? 'The session is offline, so this was not sent.' : 'The hub did not accept this.';
  } catch { /* Reported below. */ }
  $('notice').hidden = false;
  $('notice').textContent = error;
  return false;
}

async function sendMessage(queue) {
  const box = $('message');
  const text = box.value.trim();
  if (!text) return;
  box.value = '';
  fitComposer();
  if (!await send({ type: 'message', text, queue }) && !box.value) {
    box.value = text;
    fitComposer();
  }
  $('scroller').scrollTop = $('scroller').scrollHeight;
}

function fitComposer() {
  const box = $('message');
  box.style.height = 'auto';
  box.style.height = `${box.scrollHeight + 2}px`;
}

$('composer').addEventListener('submit', event => { event.preventDefault(); sendMessage(true); });
$('interrupt').addEventListener('click', () => sendMessage(false));
$('stop').addEventListener('click', () => send({ type: 'cancel' }));
$('message').addEventListener('input', fitComposer);
$('message').addEventListener('keydown', event => {
  // On a touch keyboard Enter is the only way to get a new line.
  if (event.key === 'Enter' && !event.shiftKey && !event.isComposing && matchMedia('(pointer: fine)').matches) {
    event.preventDefault();
    sendMessage(true);
  }
});

function renderLive() {
  const element = $('live');
  element.hidden = !live.kind;
  const label = { thinking: 'Thinking', text: 'Writing', tool: 'Running' }[live.kind] ?? live.kind;
  element.replaceChildren(h('b', {}, label), h('div', {}, h('span', {}, live.text)));
}

// ---- Transcript ----

function renderItem(item) {
  if (item.role === 'user') return renderUser(item.text);
  if (item.role === 'tool') return renderResult(item.text);
  return h('div', { className: 'assistant' }, markdown(item.text), (item.calls ?? []).map(renderCall));
}

function renderUser(text) {
  if (text.startsWith('Active session goal:'))
    return h('details', {}, h('summary', {}, 'Goal reminder sent to the agent'), h('pre', {}, text));
  const steering = text.match(/^User steering comments?:\s*/);
  return h('div', { className: 'user' }, steering && h('small', {}, 'Steering'), steering ? text.slice(steering[0].length) : text);
}

function renderCall(call) {
  const [first, ...rest] = call.detail.split('\n');
  const summary = h('summary', {}, h('b', {}, call.name), ' ', h('code', {}, first || rest[0] || ''));
  const lines = call.detail.split('\n').map(line => h('span', {
    className: call.name === 'edit' && line.startsWith('+ ') ? 'added' : call.name === 'edit' && line.startsWith('- ') ? 'removed' : ''
  }, line + '\n'));
  return h('details', {}, summary, h('pre', {}, lines));
}

function renderResult(text) {
  const lines = text.trim().split('\n');
  const more = lines.length > 1 ? ` (${lines.length} lines)` : '';
  return h('details', {}, h('summary', {}, `Result${more}: `, h('code', {}, lines[0].slice(0, 200))), h('pre', {}, text));
}

// ---- Markdown ----

function markdown(source) {
  const lines = source.split('\n');
  const blocks = [];
  const special = /^\s*(```|~~~|#{1,6}\s|>|[-*+]\s|\d+[.)]\s|([-*_])(\s*\2){2,}\s*$)/;
  let i = 0;

  while (i < lines.length) {
    const line = lines[i];
    let match;
    if (!line.trim()) {
      i++;
    } else if ((match = line.match(/^\s*(```+|~~~+)/))) {
      const body = [];
      for (i++; i < lines.length && !lines[i].trim().startsWith(match[1]); i++) body.push(lines[i]);
      i++;
      blocks.push(h('pre', {}, h('code', {}, body.join('\n'))));
    } else if ((match = line.match(/^\s*#{1,6}\s+(.*?)\s*#*$/))) {
      blocks.push(h('h3', {}, inline(match[1])));
      i++;
    } else if (/^\s*([-*_])(\s*\1){2,}\s*$/.test(line)) {
      blocks.push(h('hr'));
      i++;
    } else if (/^\s*>/.test(line)) {
      const body = [];
      for (; i < lines.length && /^\s*>/.test(lines[i]); i++) body.push(lines[i].replace(/^\s*>\s?/, ''));
      blocks.push(h('blockquote', {}, inline(body.join('\n'))));
    } else if (/^\s*([-*+]|\d+[.)])\s/.test(line)) {
      let list;
      [list, i] = parseList(lines, i);
      blocks.push(list);
    } else if (line.includes('|') && /^\s*\|?\s*:?-+:?\s*(\|\s*:?-+:?\s*)*\|?\s*$/.test(lines[i + 1] ?? '') && lines[i + 1].includes('-')) {
      const cells = row => row.trim().replace(/^\||\|$/g, '').split(/(?<!\\)\|/).map(cell => cell.trim().replaceAll('\\|', '|'));
      const head = h('tr', {}, cells(line).map(cell => h('th', {}, inline(cell))));
      const rows = [];
      for (i += 2; i < lines.length && lines[i].includes('|'); i++)
        rows.push(h('tr', {}, cells(lines[i]).map(cell => h('td', {}, inline(cell)))));
      blocks.push(h('div', { className: 'table' }, h('table', {}, h('thead', {}, head), h('tbody', {}, rows))));
    } else {
      const body = [line];
      for (i++; i < lines.length && lines[i].trim() && !special.test(lines[i]); i++) body.push(lines[i]);
      blocks.push(h('p', {}, inline(body.join('\n'))));
    }
  }
  return blocks;
}

function parseList(lines, i) {
  const indentOf = line => line.match(/^\s*/)[0].length;
  const indent = indentOf(lines[i]);
  const first = lines[i].match(/^\s*(?:[-*+]|(\d+)[.)])\s/);
  const list = first[1] ? h('ol', { start: Number(first[1]) }) : h('ul');

  while (i < lines.length) {
    const match = lines[i].match(/^\s*(?:[-*+]|\d+[.)])\s+(.*)$/);
    if (match && indentOf(lines[i]) > indent + 1 && list.lastChild) {
      let nested;
      [nested, i] = parseList(lines, i);
      list.lastChild.append(nested);
    } else if (match && indentOf(lines[i]) >= indent) {
      list.append(h('li', {}, inline(match[1])));
      i++;
    } else if (!match && lines[i].trim() && indentOf(lines[i]) > indent && list.lastChild) {
      list.lastChild.append('\n', ...inline(lines[i].trim()));
      i++;
    } else {
      break;
    }
  }
  return [list, i];
}

function inline(text) {
  const nodes = [];
  const pattern = /(`+)([\s\S]+?)\1|\*\*([\s\S]+?)\*\*|(?<![\w*])\*([^\s*][^*\n]*?)\*(?![\w*])|\[([^\]\n]+)\]\((https?:\/\/[^\s)]+)\)/g;
  let end = 0;
  for (const match of text.matchAll(pattern)) {
    nodes.push(text.slice(end, match.index));
    end = match.index + match[0].length;
    if (match[2] !== undefined) nodes.push(h('code', {}, match[2]));
    else if (match[3] !== undefined) nodes.push(h('strong', {}, inline(match[3])));
    else if (match[4] !== undefined) nodes.push(h('em', {}, inline(match[4])));
    else nodes.push(h('a', { href: match[6], target: '_blank', rel: 'noopener noreferrer' }, match[5]));
  }
  nodes.push(text.slice(end));
  return nodes.filter(node => node !== '');
}

// ---- Machines ----

async function renderMachines() {
  const response = await api('GET', '/api/machines');
  if (!response.ok) return;
  const machines = await response.json();
  $('machine-list').replaceChildren(...machines.map(machine => {
    const remove = h('button', { className: 'quiet' }, 'Remove');
    remove.addEventListener('click', async () => {
      // The second tap confirms: the machine has to join again to come back.
      if (remove.textContent === 'Remove') {
        remove.textContent = 'Tap again to remove';
        setTimeout(() => { remove.textContent = 'Remove'; }, 4000);
        return;
      }
      await api('DELETE', `/api/machines/${encodeURIComponent(machine.id)}`);
      renderMachines();
    });
    return h('li', {},
      h('span', {}, machine.name, h('small', {}, `Joined ${new Date(machine.joinedAt).toLocaleDateString()}`)),
      remove);
  }));
}

$('pair').addEventListener('click', async () => {
  const response = await api('POST', '/api/pair');
  if (!response.ok) return;
  $('pairing-command').textContent = (await response.json()).command;
  $('pairing').hidden = false;
});

// ---- Navigation ----

function navigate() {
  if (watching) drafts.set(watching, $('message').value);
  const previous = watching;
  const match = location.hash.match(/^#\/s\/([\w-]+)$/);
  const machines = location.hash === '#/machines';
  watching = match?.[1] ?? null;

  document.body.classList.toggle('detail-open', !!watching || machines);
  $('session').hidden = !watching;
  $('machines').hidden = !machines;
  $('pairing').hidden = true;
  if (machines) renderMachines();

  if (watching !== previous || !events) {
    $('transcript').replaceChildren();
    live = { kind: '', text: '' };
    renderLive();
    renderApproval(null);
    $('message').value = drafts.get(watching) ?? '';
    connect();
  }
  renderOverview();
  renderSession();
  fitComposer();
}

function start() {
  $('login').hidden = true;
  $('app').hidden = false;
  navigate();
}

window.addEventListener('hashchange', () => { if (!$('app').hidden) navigate(); });

if ((await api('GET', '/api/machines')).ok) start();
