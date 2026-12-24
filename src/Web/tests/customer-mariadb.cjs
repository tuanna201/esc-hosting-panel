const assert = require('node:assert/strict');
const { chromium } = require('playwright');

async function run() {
  const { ESC_BROWSER_TEST_ADMIN: admin, ESC_BROWSER_TEST_PASSWORD: password,
    ESC_BROWSER_TEST_NONCE: nonce, ESC_BROWSER_TEST_PLAN: plan } = process.env;
  assert.match(nonce || '', /^[0-9a-f]{32}$/);
  assert.equal(admin, 'http-admin-' + nonce);
  assert.equal(plan, 'browser-' + nonce);
  assert.ok(password);
  const username = 'browser-customer-' + nonce;
  const domain = 'browser-' + nonce + '.example.invalid';

  const browser = await chromium.launch();
  try {
    const page = await browser.newPage();
    page.setDefaultTimeout(15_000);
    await page.goto('http://127.0.0.1:18575');
    await page.locator('input[autocomplete=username]').fill(admin);
    await page.locator('input[autocomplete=current-password]').fill(password);
    await page.locator('.account-panel form button[type=submit], .account-panel form button:not([type])').click();
    await page.locator('nav').getByRole('button', { name: 'Khách hàng', exact: true }).click();
    await page.getByRole('button', { name: '+ Thêm khách hàng' }).click();
    const form = page.locator('.onboarding form');
    await form.getByLabel('Tên khách hàng').fill('Browser Customer Fixture');
    await form.getByLabel('Tên đăng nhập').fill(username);
    await form.getByRole('button', { name: 'Tạo mật khẩu' }).click();
    const select = form.getByLabel('Gói dịch vụ');
    await select.getByRole('option', { name: 'Browser Hosting Fixture · ' + plan }).waitFor({ state: 'attached' });
    await select.selectOption({ label: 'Browser Hosting Fixture · ' + plan });
    await form.getByLabel('Tên miền đã đăng ký', { exact: false }).fill(domain);
    const queued = page.waitForResponse(response => response.request().method() === 'POST' &&
      new URL(response.url()).pathname === '/api/v1/tenants/' + username + '/websites');
    await form.getByRole('button', { name: 'Tạo host', exact: true }).click();
    const created = await queued;
    assert.equal(created.status(), 202);
    assert.equal((await created.json()).state, 'queued');

    await page.locator('.customer-list-toolbar input').fill(domain);
    const row = page.locator('.customer-table tbody tr').filter({ hasText: domain });
    await row.getByText('Browser Customer Fixture', { exact: true }).waitFor();
    assert.equal(await row.count(), 1);
    assert.match(await row.innerText(), /Browser Customer Fixture Hosting/);
    assert.match(await row.innerText(), /Hoạt động/);
    await page.reload();
    // A fresh admin session must read the same MariaDB records.
    if (await page.locator('input[autocomplete=current-password]').count()) {
      await page.locator('input[autocomplete=username]').fill(admin);
      await page.locator('input[autocomplete=current-password]').fill(password);
      await page.locator('.account-panel form button:not([type])').click();
    }
    await page.locator('nav').getByRole('button', { name: 'Khách hàng', exact: true }).click();
    await page.locator('.customer-list-toolbar input').fill(domain);
    await row.getByText(username, { exact: true }).waitFor();
    console.log('PASS browser customer onboarding with MariaDB: account, subscription, domain and queued website persisted');
  } finally {
    await browser.close();
  }
}
run().catch(error => { console.error(error); process.exitCode = 1; });
