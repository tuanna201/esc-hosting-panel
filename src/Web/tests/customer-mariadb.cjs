const assert = require('node:assert/strict');
const { chromium } = require('playwright');
const { writeFileSync } = require('node:fs');

async function run() {
  const { ESC_BROWSER_TEST_ADMIN: admin, ESC_BROWSER_TEST_PASSWORD: password,
    ESC_BROWSER_TEST_NONCE: nonce, ESC_BROWSER_TEST_PLAN: plan } = process.env;
  assert.match(nonce || '', /^[0-9a-f]{32}$/);
  assert.equal(admin, 'http-admin-' + nonce);
  assert.equal(plan, 'browser-' + nonce);
  assert.ok(password);
  const username = 'browser-customer-' + nonce;
  const domain = 'browser-' + nonce + '.example.invalid';
  const additionalDomain = 'extra-' + nonce + '.example.invalid';
  const reseller = 'browser-reseller-' + nonce;
  const manifest = process.env.ESC_BROWSER_IIS_MANIFEST;
  const websitePath = '/api/v1/tenants/' + username + '/websites';
  const isCreate = response => response.request().method() === 'POST' &&
    new URL(response.url()).pathname === websitePath;

  const browser = await chromium.launch();
  try {
    const page = await browser.newPage();
    page.setDefaultTimeout(15_000);
    page.on('response', response => {
      const pathname = new URL(response.url()).pathname;
      if (pathname.startsWith('/api/') && response.status() >= 400)
        console.error(response.request().method(), pathname, response.status());
    });
    if (manifest) {
      // The disposable Agent only accepts .invalid bindings on the lab port.
      await page.route('http://127.0.0.1:18575' + websitePath, async route => {
        if (route.request().method() !== 'POST') return route.continue();
        const data = route.request().postDataJSON();
        assert.equal(data.port, 80);
        assert.ok([domain, additionalDomain].includes(data.hostname));
        return route.continue({ postData: JSON.stringify({ ...data, port: 49377 }) });
      });
    }
    await page.goto('http://127.0.0.1:18575');
    await page.locator('input[autocomplete=username]').fill(admin);
    await page.locator('input[autocomplete=current-password]').fill(password);
    await page.locator('.account-panel form button[type=submit], .account-panel form button:not([type])').click();
    await page.locator('nav').getByRole('button', { name: 'Khách hàng', exact: true }).click();
    await page.getByRole('button', { name: '+ Thêm khách hàng' }).click();
    const form = page.locator('.onboarding form');
    await form.getByLabel('Tên khách hàng').fill('Browser Customer Fixture');
    await form.getByLabel('Tên liên hệ *', { exact: true }).fill('Browser Owner');
    await form.getByLabel('Địa chỉ email *', { exact: true }).fill(username + '@example.com');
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
    const firstJob = await created.json();
    assert.equal(firstJob.state, 'queued');

    await page.locator('.customer-list-toolbar input').fill(domain);
    const row = page.locator('.customer-table tbody tr').filter({ hasText: domain });
    await row.getByText('Browser Customer Fixture', { exact: true }).waitFor();
    assert.equal(await row.count(), 1);
    assert.match(await row.innerText(), /Browser Customer Fixture Hosting/);
    await row.getByRole('img', { name: 'Hoạt động' }).waitFor();
    await page.reload();
    // A fresh admin session must read the same MariaDB records.
    // A reload now keeps the session, so wait until the panel either shows the signed-in menu or the sign-in form.
    await page.locator('nav').getByRole('button', { name: 'Khách hàng', exact: true })
      .or(page.locator('input[autocomplete=current-password]:visible')).first().waitFor();
    if (await page.locator('input[autocomplete=current-password]:visible').count()) {
      await page.locator('input[autocomplete=username]').fill(admin);
      await page.locator('input[autocomplete=current-password]').fill(password);
      await page.locator('.account-panel form button:not([type])').click();
    }
    await page.locator('nav').getByRole('button', { name: 'Khách hàng', exact: true }).click();
    await page.locator('.customer-list-toolbar input').fill(domain);
    await row.getByText(username, { exact: true }).waitFor();
    await row.locator('a.plesk-link').click();
    const profile = page.locator('.customer-profile');
    await profile.getByRole('button', { name: '+ Thêm miền' }).click();
    const extraForm = profile.locator('form');
    await extraForm.getByRole('textbox', { name: 'Tên miền', exact: true }).fill(additionalDomain);
    const space = extraForm.getByLabel('Không gian web');
    const label = 'Browser Customer Fixture Hosting ' + plan;
    await space.selectOption({ label });
    const addDomain = extraForm.getByRole('button', { name: 'Thêm miền', exact: true });
    assert.equal(await addDomain.isEnabled(), true, await extraForm.innerText());
    const validation = await extraForm.evaluate(form => Array.from(form.elements)
      .filter(field => field.willValidate && !field.validity.valid)
      .map(field => ({ label: field.labels?.[0]?.innerText, error: field.validationMessage })));
    assert.deepEqual(validation, []);
    const [added] = await Promise.all([page.waitForResponse(isCreate), addDomain.click()]);
    assert.equal(added.status(), 202);
    const secondJob = await added.json();
    assert.equal(secondJob.state, 'queued');
    assert.notEqual(secondJob.jobId, firstJob.jobId);
    await profile.getByRole('cell', { name: additionalDomain, exact: true }).waitFor();
    await page.locator('nav').getByRole('button', { name: 'Tên miền', exact: true }).click();
    const domains = page.locator('.admin-domain-page');
    await domains.getByLabel('Tìm tên miền hoặc khách hàng').fill(nonce);
    await domains.getByRole('button', { name: 'Tìm', exact: true }).click();
    await domains.getByText(domain, { exact: true }).waitFor();
    await domains.getByText(additionalDomain, { exact: true }).waitFor();
    await page.locator('nav').getByRole('button', { name: 'Đại lý', exact: true }).click();
    await page.getByRole('button', { name: /Thêm đại lý/ }).click();
    const resellerForm = page.locator('.resellers-page form');
    await resellerForm.getByLabel('Tên liên hệ *', { exact: true }).fill('Browser Reseller');
    await resellerForm.getByLabel('Địa chỉ email *', { exact: true }).fill(reseller + '@example.com');
    await resellerForm.getByLabel('Tên người dùng *', { exact: true }).fill(reseller);
    await resellerForm.getByLabel('Mật khẩu *', { exact: true }).fill(password);
    await resellerForm.getByLabel('Nhập lại mật khẩu *', { exact: true }).fill(password);
    await resellerForm.getByRole('button', { name: 'Đồng ý', exact: true }).click();
    await page.locator('.resellers-page').getByRole('button', { name: reseller, exact: true }).waitFor();

    await page.locator('nav').getByRole('button', { name: 'Thuê bao', exact: true }).click();
    const subscriptions = page.locator('.subscriptions-page');
    const subscriptionName = 'Renewal QA ' + nonce;
    await subscriptions.getByRole('button', { name: '+ Thêm thuê bao' }).click();
    const subscriptionForm = subscriptions.locator('form').filter({ hasText: 'Thêm thuê bao của bạn' });
    await subscriptionForm.getByRole('button', { name: /Trang web trống/ }).click();
    await subscriptionForm.getByLabel('Khách hàng').selectOption(username);
    await subscriptionForm.getByLabel('Gói dịch vụ').selectOption({ label: 'Browser Hosting Fixture · ' + plan });
    await subscriptionForm.getByLabel('Tên thuê bao', { exact: true }).fill(subscriptionName);
    const [newSubscription] = await Promise.all([
      page.waitForResponse(r => r.request().method() === 'POST' &&
        new URL(r.url()).pathname === '/api/v1/admin/tenants/' + username + '/subscriptions'),
      subscriptionForm.getByRole('button', { name: 'Thêm thuê bao', exact: true }).click()
    ]);
    assert.equal(newSubscription.status(), 201);
    const { subscriptionId } = await newSubscription.json();
    const newRow = subscriptions.getByRole('row').filter({ hasText: subscriptionName });
    await newRow.locator('[title="Hoạt động"]').waitFor();
    for (const [action, desired, visibleStatus] of [
      ['Đình chỉ', 'suspended', 'Tạm ngưng'], ['Kích hoạt', 'active', 'Hoạt động']
    ]) {
      await newRow.getByRole('checkbox').check();
      await subscriptions.getByRole('button', { name: 'Đặt trạng thái', exact: true }).click();
      await subscriptions.locator('[data-status="' + desired + '"]').click();
      await subscriptions.getByRole('heading', { name: new RegExp(action) }).waitFor();
      const [saved] = await Promise.all([
        page.waitForResponse(r => r.request().method() === 'PUT' &&
          new URL(r.url()).pathname === '/api/v1/admin/subscriptions/' + subscriptionId + '/status'),
        subscriptions.getByRole('button', { name: 'Xác nhận', exact: true }).click()
      ]);
      assert.ok(saved.ok(), 'Subscription state HTTP ' + saved.status());
      assert.equal(saved.request().postDataJSON().status, desired);
      await newRow.locator('[title="' + visibleStatus + '"]').waitFor();
    }

    const search = subscriptions.getByRole('searchbox');
    await search.fill(username);
    await subscriptions.getByRole('button', { name: 'Tìm', exact: true }).click();
    const original = subscriptions.getByRole('row').filter({ hasText: 'Browser Customer Fixture Hosting' });
    await original.getByText('Browser Customer Fixture Hosting', { exact: true }).waitFor();
    const [catalog] = await Promise.all([
      page.waitForResponse(r => r.request().method() === 'GET' && new URL(r.url()).pathname === websitePath),
      original.getByRole('link', { name: 'Quản lý trong bảng điều khiển khách hàng' }).click()
    ]);
    assert.ok(catalog.ok());
    const websites = await catalog.json();
    assert.deepEqual(websites.map(site => site.hostname).sort(), [domain, additionalDomain].sort());
    await page.locator('.domain-card').getByText(domain, { exact: true }).waitFor();
    await page.locator('.domain-card').getByText(additionalDomain, { exact: true }).waitFor();
    console.log('PASS browser: subscription created, suspended, activated and website management resolved to the correct customer');

    if (manifest) writeFileSync(manifest, JSON.stringify([
      { jobId: firstJob.jobId, hostname: domain }, { jobId: secondJob.jobId, hostname: additionalDomain }
    ]), { flag: 'wx' });
    console.log('PASS browser: reseller created, customer hosting and additional domain persisted with queued jobs');
  } finally {
    await browser.close();
  }
}
run().catch(error => { console.error(error); process.exitCode = 1; });
