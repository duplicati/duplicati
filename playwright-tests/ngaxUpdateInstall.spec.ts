import { expect, Page, test } from "@playwright/test";

const SERVER_URL = process.env.SERVER_URL || "http://localhost:8200";
const LOGIN_URL = `${SERVER_URL}/login.html`;
const NGAX_URL = `${SERVER_URL}/ngax/index.html`;
const WEBSERVICE_PASSWORD = process.env.WEBSERVICE_PASSWORD || "easy1234";

const VERSION = "2.9.9.9_canary_2099-01-01";

test.use({ locale: "en-US" });

async function login(page: Page) {
  // After a successful login the page continues to the new UI, which refreshes the
  // login token while it loads. Leaving it halfway can leave ngax with a token the
  // server already replaced, so stop at an empty page instead.
  const rootUrl = `${SERVER_URL}/`;
  await page.route(rootUrl, (route) =>
    route.fulfill({ contentType: "text/html", body: "<html></html>" }),
  );
  await page.goto(LOGIN_URL);
  await page.fill("#login-password", WEBSERVICE_PASSWORD);
  await page.click("#login-button");
  await page.waitForURL(rootUrl);
  await page.unroute(rootUrl);
}

type Updater = {
  supported: boolean;
  reason: string | null;
  installStatus: number;
  requests: string[];
  // Sends a server state with this updater state to the page
  setState: (state: string) => void;
};

// Answers as a server that found an update, with the install support taken from the
// returned object, and records the install and cancel requests
async function fakeUpdate(page: Page, supported: boolean, reason: string | null = null) {
  let updaterState = "Waiting";
  let lastState: any = null;
  let send: ((state: any) => void) | null = null;
  const withUpdate = (state: any) => ({
    ...state,
    UpdaterState: updaterState,
    UpdatedVersion: VERSION,
    UpdateDownloadLink: "https://example.invalid/download",
    UpdateDownloadProgress: 0.5,
  });

  const updater: Updater = {
    supported,
    reason,
    installStatus: 200,
    requests: [],
    setState: (state) => {
      updaterState = state;
      if (send && lastState) send(withUpdate(lastState));
    },
  };

  await page.route("**/api/v1/systeminfo*", async (route) => {
    const response = await route.fetch();
    const info = await response.json();
    info.UpdateInstallSupported = updater.supported;
    info.UpdateInstallUnsupportedReason = updater.reason;
    await route.fulfill({ response, json: info });
  });

  // The server reports its state over the websocket
  await page.routeWebSocket(/\/notifications/, (ws) => {
    const server = ws.connectToServer();
    send = (state) => ws.send(JSON.stringify(state));
    server.onMessage((message) => {
      lastState = JSON.parse(String(message));
      ws.send(JSON.stringify(withUpdate(lastState)));
    });
  });

  await page.route("**/api/v1/notifications", async (route) => {
    if (route.request().method() !== "GET") return route.continue();
    const response = await route.fetch();
    const notifications = await response.json();
    notifications.push({
      ID: 999999,
      Type: "Information",
      Title: "Found update",
      Message: VERSION,
      Action: "update:new",
      Timestamp: new Date().toISOString(),
    });
    await route.fulfill({ response, json: notifications });
  });

  await page.route(/\/api\/v1\/updates\/(install|cancel-install)$/, async (route) => {
    const path = new URL(route.request().url()).pathname;
    updater.requests.push(path.substring(path.lastIndexOf("/") + 1));
    if (updater.installStatus === 200) await route.fulfill({ json: {} });
    else
      await route.fulfill({
        status: updater.installStatus,
        json: { Error: "Update checks are disabled", Code: updater.installStatus },
      });
  });

  return updater;
}

const dialog = (page: Page) => page.locator("div.modal-dialog");
const aboutBlock = (page: Page) =>
  page.locator(".about-general__block", { hasText: "You are currently running" });
const updateNotification = (page: Page) =>
  page.locator("ul.notification li", { hasText: "New update found" });

test("ngax installs an update from the About page after confirmation", async ({ page }) => {
  await login(page);
  const updater = await fakeUpdate(page, true);
  await page.goto(`${NGAX_URL}#/about`);

  const install = aboutBlock(page).getByText("Install update now");
  await expect(install).toBeVisible();

  // Cancelling the confirmation sends nothing
  await install.click();
  await expect(dialog(page).locator(".title")).toHaveText("Install update");
  await expect(dialog(page)).toContainText(`will download ${VERSION}, stop and restart to install it`);
  await dialog(page).locator("a.button", { hasText: "Cancel" }).click();
  await expect(dialog(page)).toBeHidden();
  expect(updater.requests).toEqual([]);

  // The dialog opens again, and confirming it starts the install
  await install.click();
  await dialog(page).locator("a.button", { hasText: "Install update" }).click();
  await expect.poll(() => updater.requests).toEqual(["install"]);
});

test("ngax installs an update from the update notification", async ({ page }) => {
  await login(page);
  const updater = await fakeUpdate(page, true);
  await page.goto(`${NGAX_URL}#/home`);

  const notification = updateNotification(page);
  await notification.locator("a.button", { hasText: /^Install$/ }).click();
  await dialog(page).locator("a.button", { hasText: "Install update" }).click();
  await expect.poll(() => updater.requests).toEqual(["install"]);
});

test("ngax shows the install steps and cancels before the restart", async ({ page }) => {
  await login(page);
  const updater = await fakeUpdate(page, true);
  updater.setState("Verifying");
  await page.goto(`${NGAX_URL}#/about`);

  const notification = updateNotification(page);
  await expect(aboutBlock(page)).toContainText("Verifying update …");
  await expect(notification).toContainText("Verifying update …");
  // An install that runs cannot be started again
  await expect(aboutBlock(page).getByText("Install update now")).toBeHidden();
  await expect(notification.locator("a.button", { hasText: /^Install$/ })).toBeHidden();

  await aboutBlock(page).getByText("Cancel update").click();
  await expect.poll(() => updater.requests).toEqual(["cancel-install"]);

  // Once the helper installs the update, it can no longer be cancelled
  updater.setState("Installing");
  await expect(aboutBlock(page)).toContainText("Duplicati is restarting to install the update");
  await expect(aboutBlock(page).getByText("Cancel update")).toBeHidden();
  await expect(notification.locator("a.button", { hasText: "Cancel update" })).toBeHidden();
});

test("ngax tells why an update cannot be installed", async ({ page }) => {
  await login(page);
  await fakeUpdate(page, false, "Docker images are updated by pulling a new image");
  await page.goto(`${NGAX_URL}#/about`);

  await expect(aboutBlock(page)).toContainText(
    "The update cannot be installed automatically: Docker images are updated by pulling a new image",
  );
  await expect(aboutBlock(page).getByText("Install update now")).toBeHidden();
  await expect(
    updateNotification(page).locator("a.button", { hasText: /^Install$/ }),
  ).toBeHidden();
  await expect(updateNotification(page).locator("a.button", { hasText: "Download" })).toBeVisible();
});

test("ngax reports an install the server refuses", async ({ page }) => {
  await login(page);
  const updater = await fakeUpdate(page, true);
  updater.installStatus = 409;
  await page.goto(`${NGAX_URL}#/about`);

  await aboutBlock(page).getByText("Install update now").click();
  await dialog(page).locator("a.button", { hasText: "Install update" }).click();
  await expect(dialog(page)).toContainText("Failed to install the update: Update checks are disabled");
});
