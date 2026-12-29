import { chromium } from 'playwright';
import { createServer } from 'node:http';
import { mkdir, readFile, writeFile } from 'node:fs/promises';
import { resolve, extname, sep } from 'node:path';
import assert from 'node:assert/strict';
import { fileURLToPath } from 'node:url';

const projectRoot = fileURLToPath(new URL('../../', import.meta.url));
const root = resolve(projectRoot, 'Renatus.Front/dist');
const evidence = resolve(projectRoot, '.omo/evidence/union-oauth-member');
await mkdir(evidence, { recursive: true });
const server = createServer(async (req, res) => {
  const relative = new URL(req.url, 'http://localhost').pathname;
  let file = resolve(root, '.' + relative);
  if (!file.startsWith(root + sep)) file = resolve(root, 'index.html');
  let data;
  try { data = await readFile(file); }
  catch { file = resolve(root, 'index.html'); data = await readFile(file); }
  const types = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.png': 'image/png', '.svg': 'image/svg+xml' };
  res.writeHead(200, { 'Content-Type': types[extname(file)] ?? 'application/octet-stream' });
  res.end(data);
});
await new Promise(resolveListening => server.listen(0, '127.0.0.1', resolveListening));
const origin = `http://127.0.0.1:${server.address().port}`;
const channel = process.env.RENATUS_TEST_BROWSER_CHANNEL;
const browser = await chromium.launch({ ...(channel ? { channel } : {}), headless: true });
const identity = '11111111-1111-4111-8111-111111111111';
const interaction = '22222222-2222-4222-8222-222222222222';
const checks = [];
const captures = [];
const errors = [];
const routes = ['/oauth/union/consent', '/union/oauth/consent'];
const emptyAnnouncement = { title: '', body: '', image: '' };
const expiresAt = new Date(Date.now() + 600000).toISOString();
const site = { title: 'Renatus', description: '', heroImage: '', buttons: [], apiBaseUrl: origin, loginAnnouncement: emptyAnnouncement, siteAnnouncement: emptyAnnouncement };

async function setup(authenticated, width, state = 'ready') {
  const context = await browser.newContext({ viewport: { width, height: 900 }, locale: 'zh-CN' });
  if (authenticated) await context.addInitScript(() => sessionStorage.setItem('renatus:session', JSON.stringify({ token: 'browser-fixture-token', expiresAt: new Date(Date.now() + 600000).toISOString() })));
  const page = await context.newPage();
  page.on('pageerror', error => errors.push(error.message));
  let decisions = 0;
  await page.route('**/api/**', async route => {
    const path = new URL(route.request().url()).pathname;
    let data;
    let code = 10000;
    let message = 'ok';
    if (path === '/api/site/config') data = site;
    else if (path === '/api/account') data = { id: identity, username: 'TestPlayer', nickName: '测试玩家', email: 'test@example.com', emailVerifiedAt: new Date().toISOString(), role: 0 };
    else if (path.startsWith('/api/union/oauth2/interactions/')) {
      assert.equal(route.request().headers()['authorization'], 'Bearer browser-fixture-token');
      if (route.request().method() === 'POST') {
        decisions++;
        if (state === 'retry' && decisions === 1) { code = 10001; message = 'Union center is unavailable.'; }
        else data = { redirectUri: 'https://center.example/api/union/oauth2/continue?' + (route.request().postDataJSON().approve ? 'userInfoToken=test-only' : 'error=access_denied') };
      } else if (state === 'expired') { code = 10001; message = 'Union OAuth interaction is expired or already used.'; }
      else data = { interactionId: interaction, expiresAt, continuation: { backend: 'member', state: 'browser' } };
    } else throw new Error('Unexpected API request: ' + path);
    await route.fulfill({ json: { code, message, data } });
  });
  await page.route('https://center.example/**', route => route.fulfill({ contentType: 'text/html', body: '<html lang="zh"><title>联盟中心</title><h1>联盟中心测试接收端</h1></html>' }));
  return { page, context, get decisions() { return decisions; } };
}

async function capture(page, name) {
  await page.evaluate(async () => {
    await Promise.all(document.getAnimations().filter(animation => animation.playState === 'running').map(animation => animation.finished.catch(() => {})));
    await new Promise(resolveFrame => requestAnimationFrame(() => requestAnimationFrame(resolveFrame)));
  });
  await page.screenshot({ path: resolve(evidence, name + '.png'), fullPage: true });
  captures.push(name + '.png');
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > window.innerWidth), false);
}

try {
  for (const [index, route] of routes.entries()) {
    const unauth = await setup(false, 1280);
    await unauth.page.goto(origin + route + '?interaction=' + interaction);
    await unauth.page.waitForURL('**/login?**');
    assert.equal(new URL(unauth.page.url()).searchParams.get('returnUrl'), route + '?interaction=' + interaction);
    await capture(unauth.page, `anonymous-${index}`);
    checks.push(`anonymous returnUrl preserved for ${route}`);
    await unauth.context.close();
    for (const width of [375, 768, 1280]) {
      const view = await setup(true, width);
      await view.page.goto(origin + route + '?interaction=' + interaction);
      await view.page.getByRole('button', { name: '允许', exact: true }).waitFor();
      await capture(view.page, `consent-${index}-${width}`);
      checks.push(`${route} renders consent at ${width}px with no horizontal overflow`);
      await view.context.close();
    }
  }
  const missing = await setup(true, 375);
  await missing.page.goto(origin + routes[0]);
  await missing.page.getByText('授权请求无效或缺少交互编号。').waitFor();
  await capture(missing.page, 'missing-interaction');
  await missing.context.close();
  const expired = await setup(true, 375, 'expired');
  await expired.page.goto(origin + routes[0] + '?interaction=' + interaction);
  await expired.page.locator('#main-content').getByText('Union OAuth interaction is expired or already used.').waitFor();
  assert.equal(await expired.page.locator('.p-toast-message').count(), 0, 'Consent errors should remain inline without a duplicate toast covering mobile content');
  await capture(expired.page, 'expired-interaction');
  assert.equal(await expired.page.getByRole('button', { name: '允许', exact: true }).count(), 0);
  await expired.context.close();
  const retry = await setup(true, 1280, 'retry');
  await retry.page.goto(origin + routes[0] + '?interaction=' + interaction);
  await retry.page.getByRole('button', { name: '允许', exact: true }).click();
  await retry.page.locator('#main-content').getByText('Union center is unavailable.').waitFor();
  await capture(retry.page, 'retryable-center-error');
  await retry.page.getByRole('button', { name: '允许', exact: true }).click();
  await retry.page.waitForURL('https://center.example/**');
  assert.equal(retry.decisions, 2);
  checks.push('center error leaves approval actionable; retry follows returned continuation without Bearer in URL');
  await retry.context.close();
  const deny = await setup(true, 1280);
  await deny.page.goto(origin + routes[0] + '?interaction=' + interaction);
  await deny.page.getByRole('button', { name: '拒绝', exact: true }).click();
  await deny.page.waitForURL('https://center.example/**');
  assert.equal(new URL(deny.page.url()).searchParams.get('error'), 'access_denied');
  checks.push('denial follows center access_denied continuation');
  await deny.context.close();
  assert.deepEqual(errors, []);
  await writeFile(resolve(evidence, 'browser.json'), JSON.stringify({ checks, captures, errors, api: 'isolated API fixtures; real production frontend build and Chromium browser', changedSurface: 'consent route alias and inline-only consent errors; no style changes' }, null, 2));
  console.log(JSON.stringify({ passed: checks.length, captures: captures.length, errors }));
} finally {
  await browser.close();
  await new Promise(resolveClosed => server.close(resolveClosed));
}
