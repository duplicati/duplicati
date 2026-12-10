import { BrowserContext, expect, Page, test } from "@playwright/test";

const SERVER_URL = process.env.SERVER_URL || "http://localhost:8200";
const LOGIN_URL = `${SERVER_URL}/login.html`;
const NGAX_URL = `${SERVER_URL}/ngax/index.html`;
const WEBSERVICE_PASSWORD = process.env.WEBSERVICE_PASSWORD || "easy1234";
const OAUTH_SERVICE = "https://duplicati-oauth-handler.appspot.com/";

// Collects console errors and uncaught exceptions from the page
function collectErrors(page: Page) {
  const errors: string[] = [];
  page.on("console", (message) => {
    if (message.type() === "error") errors.push(message.text());
  });
  page.on("pageerror", (error) => errors.push(error.message));
  return errors;
}

async function login(page: Page) {
  // Stop at an empty page after the login, so ngax keeps the token it gets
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

// Stands in for the OAuth service: the login window gets a page that sends the
// message to the window that opened it, as the login page of the service does when
// the login completes, or an empty page if there is no message. The requests for
// the login page are collected.
async function standInForOAuthService(context: BrowserContext, message: string | null) {
  const logins: URL[] = [];
  await context.route(`${OAUTH_SERVICE}**`, async (route) => {
    const url = new URL(route.request().url());
    if (url.pathname === "/") logins.push(url);

    // The page answers the origin it was asked to answer
    const script =
      message === null
        ? ""
        : `<script>window.opener.postMessage(${JSON.stringify(message)}, new URLSearchParams(window.location.search).get("origin"));</script>`;
    await route.fulfill({ contentType: "text/html", body: `<html>${script}</html>` });
  });
  return logins;
}

async function startOAuthLogin(page: Page) {
  await page.goto(`${NGAX_URL}#/add`);
  await page.waitForLoadState("networkidle");
  await page.click("button.step2");
  await page.selectOption("#type", "googledrive");
  await page.locator('a[ng-click="oauth_start_token_creation()"]').click();
}

test("ngax gets the AuthID from the OAuth service", async ({ page, context }) => {
  await login(page);
  const errors = collectErrors(page);
  const logins = await standInForOAuthService(context, "authid:test-authid");

  await startOAuthLogin(page);

  await expect(page.locator("#oauth_authid")).toHaveValue("test-authid", {
    timeout: 20000,
  });

  // The login page is told which backend the AuthID is for, and where to send it
  expect(logins.length).toBeGreaterThan(0);
  expect(logins[0].searchParams.get("type")).toBe("googledrive");
  expect(logins[0].searchParams.get("origin")).toBe(new URL(SERVER_URL).origin);
  expect(errors).toEqual([]);
});

test("ngax ignores an AuthID that is not sent by the OAuth service", async ({ page, context }) => {
  await login(page);

  // The login window stays open without sending anything, so ngax keeps waiting.
  // The message that follows comes from this page itself, which is not the login window.
  const logins = await standInForOAuthService(context, null);

  await startOAuthLogin(page);
  await expect.poll(() => logins.length).toBeGreaterThan(0);

  await page.evaluate(() => window.postMessage("authid:forged-authid", "*"));
  await page.waitForTimeout(1000);

  await expect(page.locator("#oauth_authid")).toHaveValue("");
});
