// Run with node --test tests/accessibility.cjs after cargo build, using
// playwright-core with Chromium installed. LAUNCHER_EXE can select another build.
const assert = require('node:assert/strict');
const { spawn } = require('node:child_process');
const { once } = require('node:events');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const readline = require('node:readline');
const { before, after, test } = require('node:test');
const { chromium } = require('playwright-core');

let launcher, profile, browser, url;
before(async () => {
  profile = await fs.mkdtemp(path.join(os.tmpdir(), 'sims-launcher-a11y-'));
  const name = process.platform === 'win32' ? 'sims3online_launcher.exe' : 'sims3online_launcher';
  const exe = process.env.LAUNCHER_EXE || path.join(__dirname, '..', 'target', 'debug', name);
  launcher = spawn(exe, ['ui', '--port', '0', '--no-open', '--data-dir', profile],
    { windowsHide: true, stdio: ['ignore', 'pipe', 'inherit'] });
  const lines = readline.createInterface({ input: launcher.stdout });
  try {
    const [line] = await Promise.race([
      once(lines, 'line', { signal: AbortSignal.timeout(10000) }),
      once(launcher, 'exit').then(([code]) => { throw Error('Launcher exited: ' + code); }),
    ]);
    url = line.match(/http:\/\/127\.0\.0\.1:\d+/)?.[0];
    assert.ok(url, 'Expected the ephemeral loopback address in launcher output');
  } finally {
    lines.close();
  }
  browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH });
});

after(async () => {
  await browser?.close();
  if (launcher?.pid && launcher.exitCode === null) {
    const exited = once(launcher, 'exit');
    launcher.kill();
    await exited;
  }
  if (profile) await fs.rm(profile, { recursive: true, force: true });
});

const release = { tag_name: 'v1-fixture', name: 'Test release', channel: 'stable', body: 'Changes in this release.' };
const sims = [
  { id: '18031287978496800301', name: 'Available', owner: null },
  { id: '18031287978496800302', name: 'Neighbor', owner: '1' },
  { id: '18031287978496800303', name: 'My Sim', owner: '2' },
];
async function open(t, {
  gamepad = false, hasRelease = true,
  session = { active: true, stage: 'Loading world', kind: 'client', pid: 80 }, onJoin,
} = {}) {
  const page = await browser.newPage();
  page.setDefaultTimeout(7000);
  const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  t.after(async () => {
    await page.close();
    assert.deepEqual(errors, []);
  });
  if (gamepad) await page.addInitScript(() => {
    const buttons = Array.from({ length: 16 }, () => ({ pressed: false }));
    const pad = { id: 'test pad', index: 0, mapping: 'standard', connected: true, buttons, axes: [0, 0] };
    Object.defineProperty(navigator, 'getGamepads', { value: () => [pad] });
    window.pressPad = async index => {
      const frame = () => new Promise(resolve => requestAnimationFrame(resolve));
      buttons[index].pressed = true;
      await frame(); await frame();
      buttons[index].pressed = false;
      await frame(); await frame();
    };
  });
  await page.route('**/api/**', route => {
    const endpoint = new URL(route.request().url()).pathname;
    let data;
    if (endpoint === '/api/status') data = {
      config: { player_slot: 2, recent_servers: ['fixture'], auto_check_updates: false },
      session,
      update: { update_available: false, releases: hasRelease ? [release] : [], latest: hasRelease ? release : null },
    };
    else if (endpoint === '/api/logs') data = { lines: [], next_since: 0 };
    else if (endpoint === '/api/sims') data = { sims };
    else if (endpoint === '/api/join' && onJoin) return onJoin(route);
    else {
      errors.push('Unexpected fixture request: ' + endpoint);
      return route.fulfill({ status: 400, json: { error: 'Unexpected fixture request' } });
    }
    return route.fulfill({ json: data });
  });
  await page.goto(url);
  await page.locator('#session-stage-text').filter({ hasText: session.stage }).waitFor();
  return page;
}
const focusedId = page => page.evaluate(() => document.activeElement.id);

test('the session indicator follows confirmed client and host readiness', async t => {
  const session = { active: true, stage: 'Starting The Sims 3', kind: 'client', pid: 80 };
  const page = await open(t, { session });
  const pill = page.locator('#side-session-pill');
  const join = page.getByRole('button', { name: 'Join Session', exact: true });
  await page.locator('#join-server').fill('another-host');
  await page.locator('#join-sim-input').fill('Another Sim');
  assert.equal(await pill.textContent(), 'Joining');
  assert.ok(await join.isDisabled());

  for (const [kind, stage, label] of [
    ['client', 'Playing', 'Playing'],
    ['client', 'Sim claim refused', 'Claim refused'],
    ['host', 'Loading host world', 'Starting'],
    ['host', 'Hosting — friends can join', 'Hosting'],
  ]) {
    Object.assign(session, { kind, stage });
    await page.getByRole('tab', { name: 'Game Setup' }).click();
    await page.getByRole('button', { name: 'Re-check' }).click();
    await page.getByRole('tab', { name: 'Play', exact: true }).click();
    await page.locator('#session-stage-text').filter({ hasText: stage }).waitFor();
    assert.equal(await pill.textContent(), label);
    assert.ok(await join.isDisabled());
    if (stage === 'Sim claim refused') {
      assert.match(await page.locator('#session-detail').textContent(), /available Sim/);
      assert.ok(await page.locator('#btn-rejoin').isHidden());
    }
  }
});

test('retry checks the original Sim and slot, handles refusal and prevents concurrent starts', async t => {
  const previous = { server: 'previous-host', player: 5, display: 'Alice', sim: sims[2].id };
  const session = {
    active: false, kind: 'client', stage: 'Disconnected', sim_name: 'My Sim',
    error: 'Your connection to the host was lost.', retry_join: previous,
  };
  const requests = [];
  let allowReply;
  const pending = new Promise(resolve => { allowReply = resolve; });
  const page = await open(t, { session, onJoin: async route => {
    requests.push(route.request().postDataJSON());
    if (requests.length === 1) {
      await pending;
      return route.fulfill({ status: 409, json: { error: 'My Sim is controlled by another player.' } });
    }
    Object.assign(session, { active: true, stage: 'Starting The Sims 3', pid: 81, error: null, retry_join: null });
    return route.fulfill({ status: 202, json: { session } });
  } });
  assert.equal(await page.locator('#session-detail').textContent(), session.error);
  await page.locator('#join-server').fill('different-host');
  await page.locator('#join-sim-input').fill('Another Sim');
  const retry = page.getByRole('button', { name: 'Retry as My Sim' });
  const join = page.getByRole('button', { name: 'Join Session', exact: true });
  await Promise.all([
    page.waitForRequest(request => new URL(request.url()).pathname === '/api/join'),
    retry.click(),
  ]);
  try {
    assert.ok(await retry.isDisabled());
    assert.ok(await join.isDisabled());
    assert.ok(await page.getByRole('button', { name: 'Start Server' }).isDisabled());
    await retry.evaluate(el => el.click());
  } finally {
    allowReply();
  }
  await page.getByText('My Sim is controlled by another player.', { exact: true }).waitFor();
  assert.deepEqual(requests, [previous]);
  assert.equal(await page.locator('#join-server').inputValue(), 'different-host');
  assert.equal(await page.locator('#join-sim-input').inputValue(), 'Another Sim');
  assert.ok(await join.isEnabled());
  await retry.click();
  await page.locator('#session-stage-text').filter({ hasText: 'Starting The Sims 3' }).waitFor();
  assert.deepEqual(requests, [previous, previous]);
  assert.ok(await retry.isHidden());
  assert.ok(await join.isDisabled());
  assert.equal(await page.locator('#side-session-pill').textContent(), 'Joining');
});

test('keyboard selects named tabs and exposes one matching panel', async t => {
  const page = await open(t);
  const tabs = page.getByRole('tablist', { name: 'Launcher navigation' });
  assert.equal(await tabs.getAttribute('aria-orientation'), 'vertical');
  assert.equal(await tabs.getByRole('tab').count(), 4);
  await page.keyboard.press('Tab');
  for (const [key, name] of [['', 'Play'], ['ArrowDown', 'Game Setup'],
    ['End', 'Settings & Logs'], ['ArrowDown', 'Play'], ['ArrowUp', 'Settings & Logs'], ['Home', 'Play']]) {
    if (key) await page.keyboard.press(key);
    const selected = tabs.getByRole('tab', { selected: true, name, exact: true });
    assert.equal(await focusedId(page), await selected.getAttribute('id'));
    assert.equal(await page.getByRole('tabpanel').count(), 1);
    assert.equal(await selected.getAttribute('aria-controls'), await page.getByRole('tabpanel', { name }).getAttribute('id'));
  }
  await page.keyboard.press('Tab');
  assert.equal(await focusedId(page), 'join-server');
});

test('all controls exposed to assistive technology have names on each tab', async t => {
  const page = await open(t);
  const client = await page.context().newCDPSession(page);
  const roles = new Set(['tab', 'button', 'textbox', 'combobox', 'checkbox', 'spinbutton']);
  for (const tab of await page.getByRole('tab').all()) {
    await tab.click();
    const { nodes } = await client.send('Accessibility.getFullAXTree');
    const controls = nodes.filter(node => !node.ignored && roles.has(node.role.value));
    assert.ok(controls.length > 4, 'Expected the page controls as well as its four tabs');
    for (const control of controls) {
      assert.ok(control.name?.value.trim(), 'Unnamed ' + control.role.value + ' on ' + await tab.textContent());
    }
  }
});

test('release notes trap forward and reverse focus and return to their opener', async t => {
  const page = await open(t);
  await page.getByRole('tab', { name: 'Updates', exact: true }).click();
  const opener = page.getByRole('button', { name: 'View Release Notes', exact: true });
  await opener.press('Enter');
  const dialog = page.getByRole('dialog', { name: /Test release/ });
  await dialog.waitFor();
  assert.equal(await focusedId(page), 'btn-close-modal');
  await page.keyboard.press('Shift+Tab');
  assert.equal(await focusedId(page), 'btn-modal-update');
  await page.keyboard.press('Tab');
  assert.equal(await focusedId(page), 'btn-close-modal');
  await page.keyboard.press('Escape');
  await dialog.waitFor({ state: 'hidden' });
  assert.equal(await focusedId(page), await opener.getAttribute('id'));
});

test('empty release notes keep focus on Close in either direction', async t => {
  const page = await open(t, { hasRelease: false });
  await page.getByRole('tab', { name: 'Updates', exact: true }).click();
  const opener = page.getByRole('button', { name: 'View Release Notes' });
  await opener.press('Space');
  await page.getByRole('dialog', { name: 'Release Notes' }).waitFor();
  for (const key of ['Tab', 'Shift+Tab']) {
    await page.keyboard.press(key);
    assert.equal(await focusedId(page), 'btn-close-modal');
  }
  await page.keyboard.press('Enter');
  assert.equal(await focusedId(page), await opener.getAttribute('id'));
});

test('stage and ownership status are announced and polling preserves recent-host focus', async t => {
  const page = await open(t);
  assert.equal(await page.locator('#session-stage-text').getAttribute('role'), 'status');
  assert.equal(await page.locator('#global-toast').getAttribute('role'), 'status');
  const recent = page.getByRole('button', { name: 'fixture', exact: true });
  await recent.focus();
  await page.waitForResponse(response => response.url().endsWith('/api/status'));
  await page.evaluate(() => new Promise(resolve => requestAnimationFrame(resolve)));
  assert.equal(await recent.evaluate(el => el === document.activeElement), true);
  await recent.press('Enter');
  await page.getByRole('button', { name: 'Refresh Sims' }).press('Enter');
  const picker = page.getByRole('combobox', { name: 'Pick Your Sim' });
  await page.getByText('2 of 3 available to you.', { exact: true }).waitFor();
  assert.equal(await page.locator('#sim-list-status').getAttribute('role'), 'status');
  assert.equal(await picker.inputValue(), sims[2].id);
  assert.equal(await picker.getByRole('option', { name: 'Neighbor — Player 1' }).isDisabled(), true);
  await picker.press('ArrowUp');
  assert.equal(await picker.inputValue(), sims[0].id);
});

test('standard gamepad operates tabs, skips another player’s Sim and dismisses notes', async t => {
  const page = await open(t, { gamepad: true });
  const pad = index => page.evaluate(i => window.pressPad(i), index);
  await page.getByRole('tab', { name: 'Play', exact: true }).focus();
  await pad(13); await pad(0);
  assert.equal(await page.getByRole('tab', { selected: true }).textContent(), 'Game Setup');
  await pad(13); await pad(0);
  assert.equal(await page.getByRole('tab', { selected: true }).textContent(), 'Updates');
  await page.getByRole('button', { name: 'View Release Notes' }).focus();
  await pad(0);
  await page.getByRole('dialog').waitFor();
  await pad(1);
  assert.equal(await focusedId(page), 'btn-view-release-notes');
  await page.getByRole('tab', { name: 'Play', exact: true }).focus();
  await pad(0);
  await page.getByRole('button', { name: 'fixture', exact: true }).focus();
  await pad(0);
  await page.getByRole('button', { name: 'Refresh Sims' }).focus();
  await pad(0);
  const picker = page.getByRole('combobox', { name: 'Pick Your Sim' });
  await picker.focus();
  assert.equal(await picker.inputValue(), sims[2].id);
  await pad(14);
  assert.equal(await picker.inputValue(), sims[0].id);
});
