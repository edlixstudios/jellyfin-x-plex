const assert = require('node:assert/strict');
const { chromium } = require('playwright');

async function main() {
    const [baseUrl, movieId, serverId] = process.argv.slice(2);
    const browser = await chromium.launch({ channel: 'chrome' });
    const page = await browser.newPage({ locale: 'en-US' });
    page.on('pageerror', error => console.error(error.message));
    try {
        await page.goto(baseUrl + '/web/#/login?serverid=' + serverId);
        await page.locator('input[autocomplete=username]').fill('plex-admin');
        await page.locator('input[autocomplete=current-password]').fill('fixture-password');
        await page.getByRole('button', { name: 'Sign In', exact: true }).click();
        await page.waitForURL(/#\/home/);

        await page.goto(baseUrl + '/web/#/configurationpage?name=PlexBridge');
        await page.getByText('Verbunden mit Plex-Testkonto', { exact: true }).waitFor();
        await page.getByText('Plex Test / Filme', { exact: true }).waitFor();

        await page.route('**/PlexBridge/Sources', route => route.fulfill({
            status: 502,
            json: { message: 'Plex gerade nicht erreichbar.' }
        }));
        await page.reload();
        await page.getByText('Plex gerade nicht erreichbar.', { exact: true }).waitFor();
        await page.getByText('Gespeicherte Auswahl: Plex Test / Filme, Plex Test / Serien', { exact: true }).waitFor();
        assert.ok(await page.getByRole('button', { name: 'Auswahl speichern und importieren' }).isDisabled());
        await page.unroute('**/PlexBridge/Sources');

        await page.goto(baseUrl + '/web/#/details?id=' + movieId + '&serverId=' + serverId);
        await page.getByText('Beschreibung aus Plex', { exact: true }).first().waitFor();
        const stream = page.waitForResponse(response => {
            const url = new URL(response.url());
            return url.origin === baseUrl && url.pathname.includes('/Videos/')
                && url.pathname.includes('/stream') && response.ok();
        });
        await page.locator('button[data-action=resume]:visible, button[data-action=play]:visible').first().click();
        await stream;
        await page.waitForFunction(() => {
            const video = document.querySelector('video');
            return video && video.currentTime > 0.3 && !video.paused;
        });
        const video = page.locator('video').first();
        const destination = await video.evaluate(element => {
            element.currentTime = 5;
            return element.currentTime;
        });
        assert.ok(destination >= 5);
        await page.waitForFunction(() => {
            const video = document.querySelector('video');
            return video && video.currentTime > 5 && !video.seeking && !video.paused;
        });
        console.log('Verified Jellyfin Web dashboard, direct playback and seeking in Chrome.');
    } catch (error) {
        console.error((await page.locator('body').innerText()).slice(0, 900));
        throw error;
    } finally {
        await browser.close();
    }
}

main().catch(error => {
    console.error(error);
    process.exitCode = 1;
});
