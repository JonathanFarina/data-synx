// End-to-end test of the email verification page (F-7.5) in a real browser against the real API and web host, which the
// .NET test (SignInTests.VerifyEmailPage) starts after a sign-up. It opens the emailed link, then checks the page's
// handling of a used link and of a link with no token. The .NET side then checks the address is confirmed.
// Usage: node dist/test/verify-e2e.mjs <the emailed link> [chromium|firefox|webkit]
import { createRequire } from "node:module";

const require = createRequire(import.meta.url);
// eslint-disable-next-line @typescript-eslint/no-explicit-any
const playwright: any = require(process.env.DSX_PLAYWRIGHT ?? "playwright");
const [link, browserName = "chromium"] = process.argv.slice(2);
if (!link || !link.includes("/verify-email#")) {
  console.error("usage: verify-e2e.mjs <https://…/verify-email#token> [browser]");
  process.exit(2);
}

const browser = await playwright[browserName].launch();
const page = await (await browser.newContext()).newPage();
const problems: string[] = [];
page.on("pageerror", (e: Error) => problems.push(`page error: ${e.message}`));
page.on("console", (m: { type(): string; text(): string }) => {
  if (/Content Security Policy|Refused to/i.test(m.text())) problems.push(`console: ${m.text()}`);
});
const requests: string[] = [];
page.on("request", (r: { url(): string }) => requests.push(r.url()));

async function step(name: string, f: () => Promise<void>): Promise<void> {
  try {
    await f();
    if (problems.length) throw new Error(problems.join("; "));
    console.log(`pass  ${name}`);
  } catch (e) {
    console.log(`FAIL  ${name}: ${e instanceof Error ? e.message : e}`);
    await browser.close();
    process.exit(1);
  }
}

async function outcome(): Promise<string> {
  const status = page.locator("#status[data-outcome]");
  await status.waitFor({ timeout: 15_000 });
  return (await status.getAttribute("data-outcome")) ?? "";
}

const token = link.slice(link.indexOf("#") + 1);

await step("the emailed link confirms the address", async () => {
  await page.goto(link);
  const got = await outcome();
  if (got !== "verified") throw new Error(`the page says ${got}: ${await page.locator("#status").textContent()}`);
  if (!(await page.locator("#status").textContent())?.includes("confirmed")) throw new Error("no confirmation in words");
});

await step("the token leaves the address bar and never travels in a URL", async () => {
  if (page.url().includes("#") || page.url().includes(token)) throw new Error(`the address is still ${page.url()}`);
  const leaked = requests.filter((u) => u.includes(token));
  if (leaked.length) throw new Error(`the token was in a request URL: ${leaked[0]}`);
});

await step("the same link a second time says it was used (or expired), with no retry button", async () => {
  await page.goto("about:blank"); // a fresh load, as from the email again
  await page.goto(link);
  const got = await outcome();
  if (got !== "invalid") throw new Error(`the page says ${got}`);
  if (await page.locator("#again").isVisible()) throw new Error("a retry button for a used link");
});

await step("pasting a link into the tab already showing the page handles it too", async () => {
  await page.goto("about:blank");
  await page.goto(link.slice(0, link.indexOf("#")));
  await outcome(); // incomplete, from the bare page
  await page.evaluate((t: string) => { location.hash = t; }, "#" + token); // what pasting it into the address bar does
  await page.waitForFunction(() => document.querySelector("#status")?.getAttribute("data-outcome") === "invalid", undefined, { timeout: 15_000 });
  if (page.url().includes("#")) throw new Error("the token stayed in the address bar");
});

await step("a link with no token says it's incomplete without calling the API", async () => {
  const before = requests.length;
  await page.goto(link.slice(0, link.indexOf("#")));
  const got = await outcome();
  if (got !== "incomplete") throw new Error(`the page says ${got}`);
  if (requests.slice(before).some((u) => u.endsWith("/api/verify-email"))) throw new Error("it called the API anyway");
});

await browser.close();
console.log("verify-e2e: all passed");
