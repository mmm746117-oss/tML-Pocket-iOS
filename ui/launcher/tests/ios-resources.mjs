import assert from 'node:assert/strict';
import { chromium } from 'playwright';
import { createServer } from 'vite';

// Run against the real Games page and bridge with synthetic resource snapshots.
// No commercial resources or device files are required or removed by this test.
const server = await createServer({ server: { host: '127.0.0.1', port: 0 } });
await server.listen();
const address = server.httpServer.address();
const browser = await chromium.launch({
  ...(process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH
    ? { executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH }
    : {}),
});
const testDocuments =
  '/var/mobile/Containers/Data/Application/11111111-1111-1111-1111-111111111111/Documents/Data/Application/22222222-2222-2222-2222-222222222222/Documents';
const baseResources = {
  desktopPresent: true,
  desktopPath: `${testDocuments}/games/terraria`,
  desktopContentDetected: true,
  desktopContentPath: `${testDocuments}/games/terraria/nested/Content`,
  desktopExecutablePresent: true,
  desktopExecutablePath: `${testDocuments}/games/terraria/nested/Terraria_v1.4.4.9.exe`,
  desktopSource: 'steam',
  mobilePresent: true,
  mobilePath: `${testDocuments}/Imports/TerrariaMobile`,
};

async function openPage(platform = 'ios') {
  const context = await browser.newContext({ viewport: { width: 1024, height: 820 } });
  const page = await context.newPage();
  await page.addInitScript(
    ({ platform, resources }) => {
      const snapshot = {
        protocol: 1,
        systemLocale: 'en-US',
        busy: false,
        launchBlocked: false,
        message: 'Ready',
        progress: -1,
        error: null,
        retry: false,
        operation: 'state',
        ready: true,
        runtime: true,
        terraria: resources.desktopContentPath,
        terrariaSource: 'steam',
        installedTerraria: [
          { source: 'steam', version: '1.4.4.9', active: true, hasPeTextures: false },
        ],
        tml: '2025.12.3.0',
        installedVersions: [
          { id: 'default', version: '2025.12.3.0', active: true, available: true },
        ],
        iosResources: resources,
        mods: [],
        packs: [],
        patches: [],
        preferences: { language: 'en', motion: false, theme: 'light' },
        appVersion: '0.1.0',
      };
      const requests = [];
      const test = {
        snapshot,
        requests,
        failNextRemoval: false,
        nextRemovalAbsent: false,
        publish(patch = {}) {
          Object.assign(snapshot, patch);
          window.LauncherNative.onmessage({
            data: JSON.stringify({ event: 'snapshot', data: snapshot }),
          });
        },
      };
      window.resourceTest = test;
      window.LauncherNative = {
        platform,
        onmessage: null,
        postMessage(raw) {
          const request = JSON.parse(raw);
          requests.push(request);
          queueMicrotask(() => {
            const response = { id: request.id, ok: true, data: {} };
            if (request.method === 'state') response.data = snapshot;
            else if (request.method === 'store.status')
              response.data = { gog: { phase: 'disconnected', owned: false } };
            else if (request.method === 'launcher.update') response.data = { tag: '0.1.0' };
            else if (request.method === 'releases')
              response.data = { source: 'github', pinnedOnly: true, releases: [], hasMore: false };
            else if (request.method === 'terraria.mobile.inspect')
              response.data = { status: 'not-installed', packages: [], targetTml: null };
            else if (request.method === 'terraria.resources.remove') {
              if (test.failNextRemoval) {
                test.failNextRemoval = false;
                response.ok = false;
                response.error = 'Resource removal failed for this test.';
              } else {
                if (request.params.kind === 'mobile') snapshot.iosResources.mobilePresent = false;
                else
                  Object.assign(snapshot.iosResources, {
                    desktopPresent: false,
                    desktopContentDetected: false,
                    desktopContentPath: null,
                    desktopExecutablePresent: false,
                    desktopExecutablePath: null,
                  });
                test.publish();
                response.data = { removed: !test.nextRemovalAbsent };
                test.nextRemovalAbsent = false;
              }
            }
            window.LauncherNative.onmessage({ data: JSON.stringify(response) });
          });
        },
      };
    },
    { platform, resources: baseResources },
  );
  await page.goto(`http://127.0.0.1:${address.port}/?notice-required=false#games`);
  if (platform === 'ios')
    await page.getByRole('heading', { name: 'Desktop Terraria', exact: true }).waitFor();
  else await page.locator('.terraria-editions').waitFor();
  return { page, context };
}

async function removals(page) {
  return page.evaluate(() =>
    window.resourceTest.requests.filter(
      (request) => request.method === 'terraria.resources.remove',
    ),
  );
}

async function publish(page, patch) {
  await page.evaluate((patch) => window.resourceTest.publish(patch), patch);
}

try {
  const { page, context } = await openPage();
  const mobileRemove = page.getByRole('button', {
    name: 'Remove mobile IPA resources',
    exact: true,
  });
  const desktopRemove = page.getByRole('button', { name: 'Remove desktop resources', exact: true });
  await page.getByText(baseResources.desktopContentPath, { exact: true }).waitFor();
  await page.getByText(baseResources.desktopExecutablePath, { exact: true }).waitFor();
  const picker = page.locator('.library-picker');
  await picker.getByRole('button', { name: 'tModLoader', exact: true }).click();
  await page
    .getByRole('heading', { name: 'Desktop Terraria', exact: true })
    .waitFor({ state: 'hidden' });
  await picker.getByRole('button', { name: 'Terraria', exact: true }).click();
  await page.getByRole('heading', { name: 'Desktop Terraria', exact: true }).waitFor();
  if (process.env.IOS_RESOURCE_SCREENSHOT)
    await page.screenshot({ path: process.env.IOS_RESOURCE_SCREENSHOT, fullPage: true });
  assert.equal(
    await mobileRemove.isEnabled(),
    true,
    'Incomplete mobile preparation must be removable',
  );

  await mobileRemove.click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('heading', { name: 'Remove mobile IPA resources?' }).waitFor();
  assert.equal(
    (await removals(page)).length,
    0,
    'Opening a confirmation must not delete resources',
  );
  assert.match(
    await dialog.innerText(),
    /Saves, worlds, characters, mods, settings, and your original source files are kept/,
  );
  await dialog.getByRole('button', { name: 'Cancel', exact: true }).click();
  await dialog.waitFor({ state: 'hidden' });
  assert.equal((await removals(page)).length, 0, 'Cancelling must not send a removal request');

  await mobileRemove.click();
  await publish(page, { busy: true });
  await page.waitForFunction(() =>
    [...document.querySelectorAll('button')].some(
      (button) => button.textContent.includes('Confirm removal') && button.disabled,
    ),
  );
  assert.equal((await removals(page)).length, 0);
  await publish(page, { busy: false, launchBlocked: true });
  assert.equal(await dialog.getByRole('button', { name: 'Confirm removal' }).isDisabled(), true);
  await publish(page, { launchBlocked: false });
  await dialog.getByRole('button', { name: 'Confirm removal' }).click();
  await dialog.waitFor({ state: 'hidden' });
  assert.deepEqual(
    (await removals(page)).map((request) => request.params),
    [{ kind: 'mobile', confirmed: true }],
  );
  assert.equal(await mobileRemove.isDisabled(), true);
  assert.equal(await desktopRemove.isEnabled(), true);
  await page.getByText(baseResources.desktopContentPath, { exact: true }).waitFor();
  console.log(
    'PASS: scoped confirmation, cancellation, live busy/launch locks, and snapshot refresh',
  );

  await publish(page, {
    iosResources: {
      ...baseResources,
      desktopContentDetected: false,
      desktopContentPath: null,
      desktopExecutablePresent: false,
      desktopExecutablePath: null,
    },
  });
  await page
    .getByText('Imported files are present, but a usable Content directory has not been found.')
    .waitFor();
  assert.equal(await desktopRemove.isEnabled(), true, 'A partial desktop import must be removable');
  await desktopRemove.click();
  await page.evaluate(() => {
    window.resourceTest.failNextRemoval = true;
  });
  await dialog.getByRole('button', { name: 'Confirm removal' }).click();
  await dialog.getByRole('alert').waitFor();
  assert.match(await dialog.getByRole('alert').innerText(), /Resource removal failed/);
  assert.equal(
    await dialog.isVisible(),
    true,
    'A failed removal must keep the dialog available for retry',
  );
  await dialog.getByRole('button', { name: 'Confirm removal' }).evaluate((button) => {
    button.click();
    button.click();
  });
  await dialog.waitFor({ state: 'hidden' });
  const requests = await removals(page);
  assert.deepEqual(
    requests.slice(1).map((request) => request.params),
    [
      { kind: 'desktop', confirmed: true },
      { kind: 'desktop', confirmed: true },
    ],
    'A rapid double activation must only send one retry',
  );
  assert.equal(await desktopRemove.isDisabled(), true);
  assert.equal(await mobileRemove.isEnabled(), true);
  console.log('PASS: partial imports, failure reporting, retry, and duplicate request prevention');

  await mobileRemove.click();
  await page.evaluate(() => {
    window.resourceTest.nextRemovalAbsent = true;
  });
  await dialog.getByRole('button', { name: 'Confirm removal' }).click();
  await dialog.waitFor({ state: 'hidden' });
  await page.getByText('These imported resources were already absent.').waitFor();
  console.log('PASS: no-op removal reports that resources were already absent');

  await publish(page, { busy: true });
  await page.waitForFunction(() =>
    [...document.querySelectorAll('.ios-resource-actions button')].every(
      (button) => button.disabled,
    ),
  );
  await publish(page, { busy: false, launchBlocked: true });
  assert.equal(await page.locator('.ios-resource-actions button:enabled').count(), 0);
  await publish(page, { launchBlocked: false });
  await page.setViewportSize({ width: 390, height: 844 });
  await mobileRemove.scrollIntoViewIfNeeded();
  const bounds = await mobileRemove.boundingBox();
  assert.ok(
    bounds && bounds.x >= 0 && bounds.x + bounds.width <= 390,
    'Removal control must fit the narrow viewport',
  );
  await context.close();

  const android = await openPage('android');
  assert.equal(await android.page.locator('.terraria-edition').count(), 3);
  assert.equal(await android.page.locator('.ios-resource-manager').count(), 0);
  await android.context.close();
  console.log('PASS: narrow layout and existing Android edition management');
} finally {
  await browser.close();
  await server.close();
}
