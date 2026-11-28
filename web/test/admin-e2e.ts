// End-to-end test of the admin console (F-7.3) in a real browser against the real API and web host, which the .NET test
// (SignInTests.AdminConsole) starts: first setup from a one-time token, then every page. It prints one line per step and
// exits non-zero on the first failure. The .NET side then checks what the clicks changed on the server.
// Usage: node dist/test/admin-e2e.mjs <web origin> <setup token> <user email> [chromium|firefox|webkit]
import { createHmac } from "node:crypto";
import { readFileSync } from "node:fs";
import { createRequire } from "node:module";

const require = createRequire(import.meta.url);
// eslint-disable-next-line @typescript-eslint/no-explicit-any
const playwright: any = require(process.env.DSX_PLAYWRIGHT ?? "playwright");
const [web, token, userEmail, browserName = "chromium", leavingEmail = ""] = process.argv.slice(2);
if (!web || !token || !userEmail) {
  console.error("usage: admin-e2e.mjs <web origin> <setup token> <user email> [browser]");
  process.exit(2);
}

function base32(s: string): Buffer {
  const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
  let bits = 0;
  let value = 0;
  const out: number[] = [];
  for (const c of s.replace(/=+$/, "").toUpperCase()) {
    value = (value << 5) | alphabet.indexOf(c);
    bits += 5;
    if (bits >= 8) {
      out.push((value >>> (bits - 8)) & 0xff);
      bits -= 8;
    }
  }
  return Buffer.from(out);
}

/** RFC 6238 (SHA-1, 6 digits, 30 s), <paramref name="ahead"/> steps from now. */
function totp(secret: string, ahead = 0): string {
  const step = Math.floor(Date.now() / 1000 / 30) + ahead;
  const msg = Buffer.alloc(8);
  msg.writeBigUInt64BE(BigInt(step));
  const h = createHmac("sha1", base32(secret)).update(msg).digest();
  const o = h[h.length - 1]! & 0xf;
  return String((h.readUInt32BE(o) & 0x7fffffff) % 1_000_000).padStart(6, "0");
}

const browser = await playwright[browserName].launch();
const context = await browser.newContext({ acceptDownloads: true });
const page = await context.newPage();
const problems: string[] = [];
page.on("pageerror", (e: Error) => problems.push(`page error: ${e.message}`));
page.on("console", (m: { type(): string; text(): string }) => {
  if (m.type() === "error" || /Content Security Policy|Refused to/i.test(m.text())) {
    problems.push(`console: ${m.text()}`);
  }
});

const status = () => page.locator("#status");
async function expectStatus(re: RegExp, what: string): Promise<void> {
  await page.waitForFunction((src: string) => new RegExp(src).test(document.getElementById("status")?.textContent ?? ""), re.source, { timeout: 20_000 }).catch(async () => {
    throw new Error(`${what}: status was "${await status().textContent()}"`);
  });
}
async function step(name: string, f: () => Promise<void>): Promise<void> {
  try {
    await f();
    if (problems.length) {
      throw new Error(problems.join("; "));
    }
    console.log(`pass  ${name}`);
  } catch (e) {
    console.log(`FAIL  ${name}: ${e instanceof Error ? e.message : e}`);
    await browser.close();
    process.exit(1);
  }
}

let secret = "";
await step("first setup from a one-time link", async () => {
  await page.goto(`${web}/admin#/setup/${encodeURIComponent(token)}`);
  await page.getByLabel("New password", { exact: true }).fill("a long console passphrase");
  await page.getByLabel("New password again").fill("a long console passphrase");
  await page.getByRole("button", { name: "Continue" }).click();
  await page.getByText("Add this key to your authenticator app").waitFor();
  secret = (await page.locator("code.secret").first().textContent())!.trim();
  await page.getByLabel("Authenticator code").fill(totp(secret));
  await page.getByRole("button", { name: "Finish setup" }).click();
  await page.getByRole("heading", { name: "Health", exact: true }).waitFor();
});

await step("health shows the database, the outbox and the stores", async () => {
  await page.getByText("Database schema").waitFor();
  await page.getByRole("cell", { name: /\(fs-console\)/ }).waitFor();
});

await step("signing out and in again with password and code", async () => {
  await page.getByRole("button", { name: "Sign out" }).click();
  await page.getByRole("heading", { name: "Sign in", exact: true }).waitFor();
  await page.getByLabel("Email").fill("console-owner@example.com");
  await page.getByLabel("Password").fill("a long console passphrase");
  await page.getByLabel("Authenticator code").fill(totp(secret, 1));
  await page.getByRole("button", { name: "Sign in" }).click();
  await page.getByRole("heading", { name: "Health", exact: true }).waitFor();
  // A reload keeps the session (this tab only).
  await page.reload();
  await page.getByRole("heading", { name: "Health", exact: true }).waitFor();
});

await step("users: search, details, quota, tier, suspend and unsuspend", async () => {
  await page.getByRole("link", { name: "Tiers" }).click();
  await page.getByRole("heading", { name: "Tiers", exact: true }).waitFor();
  await page.getByLabel("ID").fill("console-pro");
  await page.getByLabel("Name").fill("Console Pro");
  await page.getByLabel("Quota", { exact: true }).fill("1 TB");
  await page.getByLabel("Keep old versions and trash (days)").fill("90");
  await page.getByRole("button", { name: "Save tier" }).click();
  await page.getByRole("cell", { name: "Console Pro (console-pro)" }).waitFor();

  await page.getByRole("link", { name: "Users" }).click();
  await page.getByRole("searchbox").fill(userEmail.slice(0, 8));
  await page.getByRole("button", { name: "Search" }).click();
  await page.getByRole("link", { name: userEmail }).click();
  await page.getByRole("heading", { name: userEmail }).waitFor();
  await page.getByLabel("Quota override").fill("200 GB");
  await page.getByRole("button", { name: "Save quota" }).click();
  await expectStatus(/Quota saved/, "quota");
  await page.getByLabel("Tier", { exact: true }).selectOption("console-pro");
  await page.getByRole("button", { name: "Save tier" }).click();
  await expectStatus(/Tier saved/, "tier");
  await page.getByPlaceholder("Reason (kept in the audit trail)").fill("console test");
  await page.getByRole("button", { name: "Suspend" }).click();
  await expectStatus(/Suspended/, "suspend");
  await page.getByText(/^suspended since/).waitFor();
  await page.getByRole("button", { name: "Unsuspend" }).click();
  await expectStatus(/Unsuspended/, "unsuspend");
  await page.getByRole("heading", { name: "Usage, last 30 days" }).waitFor();
});

if (leavingEmail) {
  await step("users: a user being deleted, and cancelling it at their request (F-3.9)", async () => {
    await page.getByRole("link", { name: "Users" }).click();
    await page.getByRole("searchbox").fill(leavingEmail.slice(0, 8));
    await page.getByRole("button", { name: "Search" }).click();
    await page.getByRole("cell", { name: /^being deleted: on / }).waitFor();
    await page.getByRole("link", { name: leavingEmail }).click();
    await page.getByRole("heading", { name: "Deletion" }).waitFor();
    await page.getByText(/^The user asked to delete this account on /).waitFor();
    await page.getByRole("button", { name: "Cancel deletion" }).click();
    await expectStatus(/Give a reason/, "a reason is required");
    await page.getByPlaceholder("Reason (required), e.g. ticket #4821").fill("ticket 4821: can't sign in");
    await page.getByRole("button", { name: "Cancel deletion" }).click();
    await expectStatus(/Deletion cancelled/, "cancel deletion");
    await page.getByRole("heading", { name: "Deletion" }).waitFor({ state: "detached" });
  });
}

await step("storage: test a store's connection and add a profile", async () => {
  await page.getByRole("link", { name: "Storage" }).click();
  await page.getByRole("heading", { name: "Storage", exact: true }).waitFor();
  await page.getByRole("row", { name: /fs-console/ }).getByRole("button", { name: "Test connection" }).click();
  await expectStatus(/fs-console: connection works/, "probe");
  await page.getByLabel("ID").last().fill("console-profile");
  await page.getByLabel("Name").last().fill("Console profile");
  await page.getByLabel("New data goes to").selectOption("fs-console");
  await page.getByRole("button", { name: "Save profile" }).click();
  await page.getByRole("cell", { name: "Console profile (console-profile)" }).waitFor();
});

await step("feature flags: turn one on, then back to its default", async () => {
  await page.getByRole("link", { name: "Feature flags" }).click();
  const row = page.getByRole("row", { name: /registration\.open/ });
  await row.getByRole("button", { name: /Turn (on|off)/ }).click();
  await expectStatus(/turned (on|off)/, "flag");
  await page.getByRole("button", { name: "Use default" }).first().click();
  await expectStatus(/follows its default/, "flag default");
});

await step("usage export downloads a CSV", async () => {
  await page.getByRole("link", { name: "Usage export" }).click();
  const [download] = await Promise.all([page.waitForEvent("download"), page.getByRole("button", { name: "Download" }).click()]);
  const text = readFileSync(await download.path(), "utf8");
  if (!/^[a-z_]+(,[a-z_]+)+/m.test(text)) {
    throw new Error(`not CSV: ${text.slice(0, 80)}`);
  }
});

await step("links: a reported link is taken down from the queue; takedown by URL reads only the ID", async () => {
  await page.getByRole("link", { name: "Links" }).click();
  const row = page.getByRole("row", { name: /phishing: asks for bank logins/ });
  await row.waitFor();
  await row.getByRole("button", { name: "Take down" }).click();
  await expectStatus(/taken down/, "reported link taken down");
  await page.getByText("No open reports.").waitFor();
  await page.getByLabel("Link", { exact: true }).fill(`${web}/l/018f2c1e-0000-7000-8000-000000000001#not-sent-anywhere`);
  await page.getByLabel("Reason", { exact: true }).fill("phishing");
  await page.getByRole("button", { name: "Take down" }).click();
  await expectStatus(/link|exist/i, "unknown link refused");
  if (!(await status().getAttribute("class"))?.includes("error")) {
    throw new Error("an unknown link should be refused");
  }
});

await step("admins: add a support admin and get their setup link", async () => {
  await page.getByRole("link", { name: "Admins" }).click();
  await page.getByLabel("Email").fill("console-support@example.com");
  await page.getByLabel("Name").fill("Console Support");
  await page.getByRole("button", { name: "Add" }).click();
  await page.getByText(/Give console-support@example.com this setup link/).waitFor();
  await page.getByRole("cell", { name: /console-support@example.com/ }).waitFor();
});

await step("the audit trail lists what was done", async () => {
  await page.getByRole("link", { name: "Audit" }).click();
  await page.getByRole("cell", { name: "users.suspend" }).first().waitFor();
});

await browser.close();
console.log("admin-e2e: all passed");
