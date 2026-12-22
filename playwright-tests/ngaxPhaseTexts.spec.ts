import { expect, Page, test } from "@playwright/test";
import * as fs from "fs";
import * as os from "os";
import * as path from "path";

const SERVER_URL = process.env.SERVER_URL || "http://localhost:8200";
const LOGIN_URL = `${SERVER_URL}/login.html`;
const NGAX_URL = `${SERVER_URL}/ngax/index.html`;
const WEBSERVICE_PASSWORD = process.env.WEBSERVICE_PASSWORD || "easy1234";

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

// Calls the server API through the page's own AppService, which holds the login token
function callApi(page: Page, method: "get" | "post" | "delete", url: string, body?: unknown) {
  return page.evaluate(
    ([method, url, body]) =>
      new Promise((resolve, reject) => {
        const appService = (window as any).angular
          .element(document.body)
          .injector()
          .get("AppService");
        appService[method](url, body).then(
          (response: any) => resolve(response.data),
          (error: any) => reject(new Error(`${method} ${url}: ${error.status}`)),
        );
      }),
    [method, url, body] as const,
  );
}

// Every phase the server reports has a text in the status bar, so the name of a phase,
// such as the Starting_Operation that every operation begins with, is never shown (issue #4121)
test("ngax shows a text for the phases of every operation", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await login(page);
  await page.goto(`${NGAX_URL}#/home`);
  await page.waitForLoadState("networkidle");

  const source = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-phase-source-"));
  const target = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-phase-target-"));
  const defaults: any = await callApi(page, "get", "/backupdefaults");
  defaults.Backup.Name = `Phase texts ${Date.now()}`;
  defaults.Backup.Sources = [source + path.sep];
  defaults.Backup.TargetURL = "file://" + target;
  defaults.Backup.Settings = [{ Name: "--no-encryption", Value: "true" }];
  const created: any = await callApi(page, "post", "/backups", { Backup: defaults.Backup, Schedule: null });
  const id = String(created.ID);

  try {
    await page.routeWebSocket(/\/notifications/, (ws) => {
      const server = ws.connectToServer();
      server.onMessage((message) => {
        const data = JSON.parse(String(message));
        data.ActiveTask = { Item1: 999999, Item2: id };
        data.ActiveTasks = [data.ActiveTask];
        ws.send(JSON.stringify(data));
      });
    });
    let phase = "Starting_Operation";
    await page.route("**/api/v1/progressstate?taskid=*", (route) =>
      route.fulfill({ contentType: "application/json", body: JSON.stringify({ Phase: phase, OverallProgress: 0 }) }),
    );

    const stateText = page.locator("div.state div.task-state-info");
    await page.reload();
    await expect(stateText).toContainText("Starting operation …", { timeout: 15000 });
    await expect(stateText).not.toContainText("Starting_Operation");

    phase = "RestoreTest_Verify";
    await expect(stateText).toContainText("Verifying restored files …", { timeout: 15000 });
  } finally {
    await page.unrouteAll({ behavior: "ignoreErrors" });
    await callApi(page, "delete", `/backup/${id}?delete-local-db=true&delete-remote-files=false`);
    fs.rmSync(source, { recursive: true, force: true });
    fs.rmSync(target, { recursive: true, force: true });
  }
});
