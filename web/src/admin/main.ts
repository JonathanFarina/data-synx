// The admin console (F-7.3, D-59): a page over the admin API. It never sees user content or names (the API has none to
// give); the admin's session token lives in this tab's sessionStorage only, and goes only to the API.
import { type Bytes, fromHex, guidBytes, guidText } from "../formats/bytes.js";
import { Code, RpcError } from "../rpc/grpcweb.js";
import { AdminApi, type AdminInfo, type Probe, providerName, Role, roleName, type Session, type Store } from "./api.js";

const SessionKey = "dsx-admin-session";

export function el<K extends keyof HTMLElementTagNameMap>(tag: K, props: Partial<HTMLElementTagNameMap[K]> & { class?: string } = {}, ...children: (Node | string)[]): HTMLElementTagNameMap[K] {
  const e = document.createElement(tag);
  const { class: cls, ...rest } = props;
  Object.assign(e, rest);
  if (cls) {
    e.className = cls;
  }
  e.append(...children);
  return e;
}

/** Bytes in the units people read (decimal), or "unlimited". */
export function formatBytes(n: number | null): string {
  if (n === null) {
    return "unlimited";
  }
  const units = ["B", "KB", "MB", "GB", "TB", "PB"];
  let v = n;
  let i = 0;
  while (v >= 1000 && i < units.length - 1) {
    v /= 1000;
    i++;
  }
  return i === 0 ? `${n} B` : `${v.toFixed(v < 10 ? 1 : 0)} ${units[i]}`;
}

/** "10 GB", "1.5TB", "500 mb", "123" (bytes) → bytes; empty → null; anything else throws. */
export function parseBytes(text: string): number | null {
  const t = text.trim();
  if (t === "") {
    return null;
  }
  const m = /^(\d+(?:\.\d+)?)\s*(b|kb|mb|gb|tb|pb)?$/i.exec(t);
  if (!m) {
    throw new Error(`"${text}" isn't a size (try "50 GB").`);
  }
  const power = ["b", "kb", "mb", "gb", "tb", "pb"].indexOf((m[2] ?? "b").toLowerCase());
  return Math.round(Number(m[1]) * 1000 ** power);
}

/** A user's state for lists: suspended, being deleted (and when), or active. */
function userState(u: { suspended: boolean; deletesAt: number }): string {
  return u.suspended ? "suspended" : u.deletesAt > 0 ? `being deleted: on ${date(u.deletesAt)}` : "active";
}

const date = (s: number): string => (s === 0 ? "never" : new Date(s * 1000).toISOString().replace("T", " ").slice(0, 16) + " UTC");
const day = (d: Date): string => d.toISOString().slice(0, 10);

function errorText(e: unknown): string {
  if (e instanceof RpcError || e instanceof Error) {
    return e.message;
  }
  return "Something went wrong.";
}

function table(head: string[], rows: (Node | string)[][]): HTMLTableElement {
  return el("table", {}, el("thead", {}, el("tr", {}, ...head.map((h) => el("th", { scope: "col" }, h)))), el("tbody", {}, ...rows.map((r) => el("tr", {}, ...r.map((c) => el("td", {}, c))))));
}

let fields = 0;

/** A labelled control: the label names it alone (not its options or value). */
function field(label: string, input: HTMLInputElement | HTMLSelectElement | HTMLTextAreaElement): HTMLDivElement {
  input.id ||= `f${++fields}`;
  return el("div", { class: "field" }, el("label", { htmlFor: input.id }, label), input);
}

function input(props: Partial<HTMLInputElement> = {}): HTMLInputElement {
  return el("input", { autocomplete: "off", ...props });
}

function select(options: [string, string][], value: string): HTMLSelectElement {
  const s = el("select", {}, ...options.map(([v, label]) => el("option", { value: v }, label)));
  s.value = value;
  return s;
}

function button(text: string, onClick: () => void | Promise<void>, cls = ""): HTMLButtonElement {
  const b = el("button", { type: "button", class: cls }, text);
  b.addEventListener("click", () => void onClick());
  return b;
}

class Console {
  private readonly main = document.querySelector("main")!;
  private readonly nav = document.querySelector("nav")!;
  private readonly status = document.getElementById("status")!;
  private me: AdminInfo | null = null;

  constructor(private readonly api: AdminApi) {}

  say(text: string, error = false): void {
    this.status.textContent = text;
    this.status.className = error ? "status error" : "status";
  }

  /** Runs an action, showing its outcome; a lost session goes back to sign-in. */
  async act(what: () => Promise<void>, done?: string): Promise<void> {
    try {
      this.say("Working…");
      await what();
      if (done !== undefined) {
        this.say(done);
      } else if (this.status.textContent === "Working…") {
        this.say(""); // the action said nothing itself
      }
    } catch (e) {
      if (e instanceof RpcError && e.code === Code.Unauthenticated) {
        this.signOutLocally();
        this.say("Your session has ended. Sign in again.", true);
        await this.route();
        return;
      }
      this.say(errorText(e), true);
    }
  }

  private show(title: string, ...nodes: Node[]): void {
    document.title = `${title} · DataSynx admin`;
    this.main.replaceChildren(el("h1", {}, title), ...nodes);
  }

  private signOutLocally(): void {
    this.api.token = null;
    this.me = null;
    try {
      sessionStorage.removeItem(SessionKey);
    } catch {
      // storage unavailable: nothing was kept
    }
  }

  private keep(s: Session): void {
    this.api.token = s.token;
    try {
      sessionStorage.setItem(SessionKey, s.token);
    } catch {
      // storage unavailable: the session lasts as long as the page
    }
  }

  async start(): Promise<void> {
    try {
      this.api.token = sessionStorage.getItem(SessionKey);
    } catch {
      this.api.token = null;
    }
    window.addEventListener("hashchange", () => void this.route());
    await this.route();
  }

  async route(): Promise<void> {
    const [page = "", arg = ""] = location.hash.replace(/^#\/?/, "").split("/");
    if (page === "setup") {
      this.nav.replaceChildren();
      this.setup(decodeURIComponent(arg));
      return;
    }
    if (!this.api.token) {
      this.nav.replaceChildren();
      this.signIn();
      return;
    }
    if (!this.me) {
      try {
        this.me = await this.api.whoAmI();
      } catch (e) {
        this.signOutLocally();
        this.say(e instanceof RpcError && e.code === Code.Unauthenticated ? "Your session has ended. Sign in again." : errorText(e), true);
        this.signIn();
        return;
      }
    }
    this.drawNav(page || "health");
    this.say("");
    switch (page) {
      case "users":
        await (arg ? this.userPage(guidBytes(arg)) : this.users());
        break;
      case "tiers":
        await this.tiers();
        break;
      case "storage":
        await this.storage();
        break;
      case "flags":
        await this.flags();
        break;
      case "usage":
        this.usage();
        break;
      case "links":
        await this.links();
        break;
      case "admins":
        await this.admins();
        break;
      case "audit":
        await this.audit();
        break;
      default:
        await this.health();
    }
  }

  private drawNav(current: string): void {
    const pages: [string, string][] = [["health", "Health"], ["users", "Users"], ["tiers", "Tiers"], ["storage", "Storage"], ["flags", "Feature flags"], ["usage", "Usage export"], ["links", "Links"]];
    if (this.me?.role === Role.Owner) {
      pages.push(["audit", "Audit"], ["admins", "Admins"]);
    }
    this.nav.replaceChildren(
      ...pages.map(([id, label]) => el("a", { href: `#/${id}`, ...(id === current ? { ariaCurrent: "page" } : {}) }, label)),
      el("span", { class: "who" }, `${this.me?.email ?? ""} (${roleName(this.me?.role ?? Role.Unspecified)})`),
      button("Sign out", async () => {
        await this.api.logout().catch(() => undefined);
        this.signOutLocally();
        location.hash = "#/";
        await this.route();
      }, "link"),
    );
  }

  // ---- Sign-in and first setup ----

  private signIn(): void {
    const email = input({ type: "email", autocomplete: "username", required: true });
    const password = input({ type: "password", autocomplete: "current-password", required: true });
    const code = input({ inputMode: "numeric", autocomplete: "one-time-code", required: true, pattern: "[0-9]{6}" });
    const form = el("form", { class: "card" }, field("Email", email), field("Password", password), field("Authenticator code", code), el("button", { type: "submit" }, "Sign in"));
    form.addEventListener("submit", (ev) => {
      ev.preventDefault();
      void this.act(async () => {
        this.keep(await this.api.login(email.value.trim(), password.value, code.value.trim()));
        password.value = "";
        await this.route();
      });
    });
    this.show("Sign in", form);
  }

  private setup(token: string): void {
    const password = input({ type: "password", autocomplete: "new-password", minLength: 12, required: true });
    const again = input({ type: "password", autocomplete: "new-password", required: true });
    const form = el("form", { class: "card" },
      el("p", {}, "Choose a password (at least 12 characters). Next you'll add this account to an authenticator app."),
      field("New password", password), field("New password again", again), el("button", { type: "submit" }, "Continue"));
    form.addEventListener("submit", (ev) => {
      ev.preventDefault();
      if (password.value !== again.value) {
        this.say("The passwords don't match.", true);
        return;
      }
      void this.act(async () => {
        const { secret, uri } = await this.api.setup(token, password.value);
        password.value = again.value = "";
        const code = input({ inputMode: "numeric", autocomplete: "one-time-code", required: true, pattern: "[0-9]{6}" });
        const confirm = el("form", { class: "card" },
          el("p", {}, "Add this key to your authenticator app, then enter the code it shows."),
          el("p", {}, el("code", { class: "secret" }, secret)),
          el("p", { class: "muted" }, el("code", { class: "secret" }, uri)),
          field("Authenticator code", code), el("button", { type: "submit" }, "Finish setup"));
        confirm.addEventListener("submit", (e2) => {
          e2.preventDefault();
          void this.act(async () => {
            this.keep(await this.api.confirmSetup(token, code.value.trim()));
            location.hash = "#/health";
          });
        });
        this.show("Set up your admin account", confirm);
      });
    });
    this.show("Set up your admin account", form);
  }

  // ---- Pages ----

  private async health(): Promise<void> {
    await this.act(async () => {
      const h = await this.api.health();
      const rows: [string, string][] = [
        ["Server version", h.version],
        ["Database schema", String(h.schemaVersion)],
        ["Database round trip", `${h.databaseMs} ms`],
        ["Accounts", String(h.accounts)],
        ["Open uploads", String(h.openUploads)],
        ["Emails waiting", `${h.emailsWaiting}${h.oldestWaitingEmail ? ` (oldest since ${date(h.oldestWaitingEmail)})` : ""}`],
        ["Emails that failed", String(h.emailsFailed)],
      ];
      this.show("Health",
        el("dl", { class: "facts" }, ...rows.flatMap(([k, v]) => [el("dt", {}, k), el("dd", {}, v)])),
        el("h2", {}, "Stores"),
        this.storeTable(h.stores, false));
    });
  }

  private storeTable(stores: Store[], actions: boolean): HTMLTableElement {
    return table(["Store", "Provider", "State", "Last check", ...(actions ? [""] : [])], stores.map((s) => [
      `${s.displayName} (${s.id})`,
      providerName(s.provider),
      s.loadError ? `can't load: ${s.loadError}` : s.disabled ? "disabled (no new writes)" : "in use",
      s.lastProbe === 0 ? "never" : `${s.lastProbeOk ? "ok" : "FAILED"}, ${date(s.lastProbe)}`,
      ...(actions ? [el("span", { class: "row-actions" },
        button("Test connection", () => this.act(async () => this.showProbe(s.id, await this.api.probeStore(s.id)))),
        button(s.disabled ? "Enable" : "Disable", () => this.act(async () => {
          await this.api.setStoreDisabled(s.id, !s.disabled);
          await this.storage();
        }, `${s.id} ${s.disabled ? "enabled" : "disabled"}.`)),
        button("Change…", () => this.editStore(s)))] : []),
    ]));
  }

  private showProbe(id: string, p: Probe): void {
    this.say(`${id}: ${p.ok ? "connection works" : "connection FAILED"} — ${p.steps.map((s) => `${s.name} ${s.ok ? "ok" : `failed (${s.error})`} ${s.ms} ms`).join("; ")}`, !p.ok);
  }

  private async users(): Promise<void> {
    const q = input({ type: "search", placeholder: "Email address (start of it) or account ID", minLength: 3 });
    const results = el("div");
    const form = el("form", { class: "inline" }, q, el("button", { type: "submit" }, "Search"));
    const search = async (token = ""): Promise<void> => {
      const { users, next } = await this.api.searchUsers(q.value.trim(), token);
      results.replaceChildren(
        users.length === 0 ? el("p", { class: "muted" }, "No accounts match.") : table(["Email", "Verified", "Tier", "State", "Since"], users.map((u) => [
          el("a", { href: `#/users/${guidText(u.id)}` }, u.email), u.verified ? "yes" : "no", u.tier, userState(u), date(u.created),
        ])),
        ...(next ? [button("More", () => this.act(() => search(next)))] : []));
    };
    form.addEventListener("submit", (ev) => {
      ev.preventDefault();
      void this.act(() => search());
    });
    this.show("Users", form, results);
    q.focus();
  }

  private async userPage(id: Bytes): Promise<void> {
    await this.act(async () => {
      const [u, tiers, profiles] = await Promise.all([this.api.user(id), this.api.tiers(), this.api.profiles()]);
      const reason = input({ placeholder: "Reason (kept in the audit trail)", maxLength: 200 });
      const quota = input({ value: u.quotaOverride === null ? "" : formatBytes(u.quotaOverride), placeholder: "e.g. 200 GB; empty: the tier's quota" });
      const tier = select(tiers.map((t) => [t.id, `${t.displayName} (${t.id})`]), u.summary.tier);
      const profile = select([["", "— the tier's or default —"], ...profiles.map((p): [string, string] => [p.id, `${p.displayName} (${p.id})`])], u.profileSource === "account" ? u.profile : "");
      const today = new Date();
      const usage = el("div");
      const facts: [string, string][] = [
        ["Account ID", guidText(u.summary.id)],
        ["Email verified", u.summary.verified ? "yes" : "no"],
        ["Two-step sign-in", u.mfa ? "on" : "off"],
        ["Devices", String(u.devices)],
        ["Last seen", date(u.lastSeen)],
        ["Stored", `${formatBytes(u.logical)} (${formatBytes(u.physical)} encrypted)`],
        ["Quota", `${formatBytes(u.quota)} (${u.quotaBasis === 2 ? "stored bytes" : "file sizes"})`],
        ["Storage profile", `${u.profile || "none"} (${u.profileSource || "—"}); new data goes to ${u.writeStore || "—"}`],
        ["State", u.summary.suspended ? `suspended since ${date(u.suspendedAt)}` : userState(u.summary)],
      ];
      if (u.summary.deletesAt > 0) {
        facts.push(["Shares and links", `${u.sharesPaused} shares and ${u.linksPaused} links, paused`]);
      }
      const cancelReason = input({ placeholder: "Reason (required), e.g. ticket #4821", maxLength: 200 });
      const refresh = async (): Promise<void> => this.userPage(id);
      this.show(u.summary.email,
        el("dl", { class: "facts" }, ...facts.flatMap(([k, v]) => [el("dt", {}, k), el("dd", {}, v)])),
        ...(u.summary.deletesAt > 0 ? [
          el("h2", {}, "Deletion"),
          el("div", { class: "card" },
            el("p", {}, `The user asked to delete this account on ${date(u.deletionRequestedAt)}. On ${date(u.summary.deletesAt)} its shares and links end, its records are deleted and its stored data is removed from every store.`),
            el("p", { class: "muted" }, "Only the user can ask for deletion; their password and two-step code are needed. Cancel only when the user asks you to (for example, they can't sign in to cancel it themselves). It's recorded in the audit log with the reason."),
            el("div", { class: "inline" }, cancelReason, button("Cancel deletion", () => this.act(async () => { await this.api.cancelDeletion(id, cancelReason.value.trim()); await refresh(); }, "Deletion cancelled. Recorded in the audit log; the user is emailed.")))),
        ] : []),
        el("h2", {}, "Change"),
        el("div", { class: "card" },
          u.summary.suspended
            ? el("div", { class: "inline" }, button("Unsuspend", () => this.act(async () => { await this.api.unsuspend(id); await refresh(); }, "Unsuspended.")))
            : el("div", { class: "inline" }, reason, button("Suspend", () => this.act(async () => { await this.api.suspend(id, reason.value.trim()); await refresh(); }, "Suspended: their sessions have ended."), "danger")),
          el("div", { class: "inline" }, field("Quota override", quota), button("Save quota", () => this.act(async () => { await this.api.setQuotaOverride(id, parseBytes(quota.value)); await refresh(); }, "Quota saved."))),
          el("div", { class: "inline" }, field("Tier", tier), button("Save tier", () => this.act(async () => { await this.api.setUserTier(id, tier.value); await refresh(); }, "Tier saved."))),
          el("div", { class: "inline" }, field("Storage profile", profile), button("Save profile", () => this.act(async () => { await this.api.setUserProfile(id, profile.value); await refresh(); }, "Storage profile saved.")))),
        el("h2", {}, "Usage, last 30 days"),
        usage);
      const days = await this.api.usage(id, day(new Date(today.getTime() - 29 * 86400_000)), day(today));
      usage.replaceChildren(table(["Day", "Stored", "Uploaded", "Downloaded", "Through links"], days.map((d) => [
        d.day, d.logical === null ? "—" : formatBytes(d.logical), formatBytes(d.upload), formatBytes(d.download), formatBytes(d.link),
      ])));
    });
  }

  private async tiers(): Promise<void> {
    await this.act(async () => {
      const [tiers, profiles] = await Promise.all([this.api.tiers(), this.api.profiles()]);
      const id = input({ placeholder: "id (a–z, 0–9, -)", pattern: "[a-z0-9\\-]{1,32}" });
      const name = input({ placeholder: "Display name" });
      const quota = input({ placeholder: "Quota, e.g. 50 GB (empty: unlimited)" });
      const basis = select([["1", "Quota counts file sizes"], ["2", "Quota counts stored bytes"]], "1");
      const maxFile = input({ placeholder: "Largest file (empty: no limit)" });
      const retention = input({ type: "number", min: "1", max: "3650", value: "30" });
      const fill = (t: (typeof tiers)[number]): void => {
        id.value = t.id;
        name.value = t.displayName;
        quota.value = t.quota === null ? "" : formatBytes(t.quota);
        basis.value = String(t.quotaBasis || 1);
        maxFile.value = t.maxFile === null ? "" : formatBytes(t.maxFile);
        retention.value = String(t.retentionDays);
      };
      const profileOptions: [string, string][] = [["", "— default —"], ...profiles.map((p): [string, string] => [p.id, p.id])];
      const form = el("form", { class: "card" },
        el("h2", {}, "Add or change a tier"),
        field("ID", id), field("Name", name), field("Quota", quota), field("Quota basis", basis), field("Largest file", maxFile), field("Keep old versions and trash (days)", retention),
        el("button", { type: "submit" }, "Save tier"));
      form.addEventListener("submit", (ev) => {
        ev.preventDefault();
        void this.act(async () => {
          await this.api.upsertTier({ id: id.value.trim(), displayName: name.value.trim(), quota: parseBytes(quota.value), quotaBasis: Number(basis.value), maxFile: parseBytes(maxFile.value), retentionDays: Number(retention.value) });
          await this.tiers();
        }, "Tier saved.");
      });
      this.show("Tiers",
        table(["Tier", "Quota", "Largest file", "History", "Accounts", "Storage profile", ""], tiers.map((t) => {
          const p = select(profileOptions, t.profile);
          p.ariaLabel = `Storage profile for ${t.id}`;
          p.addEventListener("change", () => void this.act(async () => { await this.api.setTierProfile(t.id, p.value); }, `Storage profile of ${t.id} saved.`));
          return [`${t.displayName} (${t.id})`, `${formatBytes(t.quota)}${t.quotaBasis === 2 ? " stored" : ""}`, formatBytes(t.maxFile), `${t.retentionDays} days`, String(t.accounts), p,
            el("span", { class: "row-actions" }, button("Edit", () => fill(t)), button("Delete", () => this.act(async () => { await this.api.deleteTier(t.id); await this.tiers(); }, `Tier ${t.id} deleted.`), "danger"))];
        })),
        form);
    });
  }

  private async storage(): Promise<void> {
    await this.act(async () => {
      const [stores, profiles] = await Promise.all([this.api.stores(), this.api.profiles()]);
      const sid = input({ placeholder: "id (a–z, 0–9, -)" });
      const provider = select([["1", "S3 or S3-compatible"], ["2", "Azure Blob"], ["3", "Google Cloud Storage"], ["4", "File system"]], "1");
      const sname = input({ placeholder: "Display name" });
      const settings = el("textarea", { rows: 4, placeholder: '{"bucket": "…", "region": "…"}', spellcheck: false });
      const credentials = el("textarea", { rows: 3, placeholder: "Credentials JSON (secret; never shown again)", spellcheck: false, autocomplete: "off" });
      const addStore = el("form", { class: "card" }, el("h2", {}, "Add a store"),
        field("ID", sid), field("Provider", provider), field("Name", sname), field("Settings (JSON)", settings), field("Credentials (JSON)", credentials),
        el("p", { class: "muted" }, "The store is tested before it's saved: a write, a read and a delete."),
        el("button", { type: "submit" }, "Test and save"));
      addStore.addEventListener("submit", (ev) => {
        ev.preventDefault();
        void this.act(async () => {
          const r = await this.api.addStore(sid.value.trim(), Number(provider.value), sname.value.trim(), settings.value.trim(), credentials.value.trim());
          credentials.value = "";
          this.showProbe(sid.value.trim(), r.probe);
          if (r.saved) {
            await this.storage();
            this.say(`Store ${sid.value.trim()} saved: the test passed.`);
          }
        });
      });
      const pid = input({ placeholder: "id" });
      const pname = input({ placeholder: "Display name" });
      const writeStore = select(stores.map((s) => [s.id, s.id]), stores[0]?.id ?? "");
      const isDefault = input({ type: "checkbox" });
      const addProfile = el("form", { class: "card" }, el("h2", {}, "Add or change a storage profile"),
        field("ID", pid), field("Name", pname), field("New data goes to", writeStore), el("label", { class: "check" }, isDefault, " The default profile"),
        el("button", { type: "submit" }, "Save profile"));
      addProfile.addEventListener("submit", (ev) => {
        ev.preventDefault();
        void this.act(async () => {
          await this.api.upsertProfile({ id: pid.value.trim(), displayName: pname.value.trim(), writeStore: writeStore.value, isDefault: isDefault.checked });
          await this.storage();
        }, "Profile saved.");
      });
      this.show("Storage",
        el("h2", {}, "Stores"), this.storeTable(stores, true), addStore,
        el("h2", {}, "Profiles"),
        table(["Profile", "New data goes to", "Default", "Tiers", "Accounts", ""], profiles.map((p) => [
          `${p.displayName} (${p.id})`, p.writeStore, p.isDefault ? "yes" : "", String(p.tiers), String(p.accounts),
          el("span", { class: "row-actions" },
            button("Edit", () => { pid.value = p.id; pname.value = p.displayName; writeStore.value = p.writeStore; isDefault.checked = p.isDefault; }),
            button("Delete", () => this.act(async () => { await this.api.deleteProfile(p.id); await this.storage(); }, `Profile ${p.id} deleted.`), "danger")),
        ])),
        addProfile);
    });
  }

  private editStore(s: Store): void {
    const name = input({ value: s.displayName });
    const settings = el("textarea", { rows: 4, value: s.settingsJson, spellcheck: false });
    const credentials = el("textarea", { rows: 3, placeholder: `Set now: ${s.credentialKeys.join(", ") || "none"}. Empty keeps them.`, spellcheck: false, autocomplete: "off" });
    const form = el("form", { class: "card" }, field("Name", name), field("Settings (JSON)", settings), field("New credentials (JSON)", credentials),
      el("button", { type: "submit" }, "Test and save"), button("Cancel", () => this.storage()));
    form.addEventListener("submit", (ev) => {
      ev.preventDefault();
      void this.act(async () => {
        const r = await this.api.updateStore(s.id, {
          ...(name.value !== s.displayName ? { displayName: name.value } : {}),
          ...(settings.value !== s.settingsJson ? { settingsJson: settings.value } : {}),
          ...(credentials.value.trim() ? { credentialsJson: credentials.value.trim() } : {}),
        });
        credentials.value = "";
        if (r.probe.steps.length > 0) {
          this.showProbe(s.id, r.probe);
        }
        if (r.saved) {
          await this.storage();
          this.say(`Store ${s.id} saved.`);
        }
      });
    });
    this.show(`Store ${s.id}`, form);
  }

  private async flags(): Promise<void> {
    await this.act(async () => {
      const flags = await this.api.flags();
      this.show("Feature flags", table(["Flag", "What it does", "State", ""], flags.map((f) => [
        el("code", {}, f.key), f.description, `${f.enabled ? "on" : "off"}${f.overridden ? "" : " (default)"}`,
        el("span", { class: "row-actions" },
          button(f.enabled ? "Turn off" : "Turn on", () => this.act(async () => { await this.api.setFlag(f.key, !f.enabled); await this.flags(); }, `${f.key} turned ${f.enabled ? "off" : "on"}.`)),
          ...(f.overridden ? [button("Use default", () => this.act(async () => { await this.api.setFlag(f.key, null); await this.flags(); }, `${f.key} follows its default.`))] : [])),
      ])));
    });
  }

  private usage(): void {
    const today = new Date();
    const from = input({ type: "date", value: day(new Date(today.getTime() - 30 * 86400_000)), required: true });
    const to = input({ type: "date", value: day(today), required: true });
    const format = select([["csv", "CSV"], ["json", "JSON"]], "csv");
    const account = input({ placeholder: "Account ID (optional: all accounts)" });
    const form = el("form", { class: "card" }, field("From", from), field("To", to), field("Format", format), field("One account", account), el("button", { type: "submit" }, "Download"));
    form.addEventListener("submit", (ev) => {
      ev.preventDefault();
      void this.act(async () => {
        const data = await this.api.exportUsage(from.value, to.value, format.value as "csv" | "json", account.value.trim() ? guidBytes(account.value.trim()) : null);
        const url = URL.createObjectURL(new Blob([data], { type: format.value === "csv" ? "text/csv" : "application/json" }));
        const a = el("a", { href: url, download: `datasynx-usage-${from.value}-${to.value}.${format.value}` });
        document.body.append(a);
        a.click();
        a.remove();
        setTimeout(() => URL.revokeObjectURL(url), 60_000);
      }, "Usage exported.");
    });
    this.show("Usage export", el("p", { class: "muted" }, "Stored bytes, uploads, downloads and link downloads per account and day, for billing."), form);
  }

  private async links(): Promise<void> {
    const link = input({ placeholder: "The link's URL, or its ID", required: true });
    const reason = input({ placeholder: "Reason (shown to the owner, kept in the audit trail)", maxLength: 200, required: true });
    const form = el("form", { class: "card" }, field("Link", link), field("Reason", reason), el("button", { type: "submit", class: "danger" }, "Take down"));
    form.addEventListener("submit", (ev) => {
      ev.preventDefault();
      void this.act(async () => {
        await this.api.takedownLink(linkIdOf(link.value), reason.value.trim());
        link.value = reason.value = "";
        await this.links();
      }, "Taken down: the link no longer opens.");
    });
    const reports = el("div");
    this.show("Links",
      el("h2", {}, "Reports"), reports,
      el("h2", {}, "Take down a link"),
      el("p", { class: "muted" }, "Only the link's ID is read from a URL: the part after # (the key) is never sent anywhere."), form);
    await this.act(async () => {
      const open = await this.api.linkReports();
      if (open.length === 0) {
        reports.replaceChildren(el("p", { class: "muted" }, "No open reports."));
        return;
      }
      // One row per link, newest report first; resolving acts on all of a link's open reports.
      const byLink = new Map<string, typeof open>();
      for (const r of open) {
        const k = guidText(r.linkId);
        byLink.set(k, [...(byLink.get(k) ?? []), r]);
      }
      reports.replaceChildren(table(["Link", "Reports", "Latest", "Still opens", ""], [...byLink.entries()].map(([id, rs]) => {
        const why = input({ placeholder: "Reason", maxLength: 200, value: reasonName(rs[0]!.reason) });
        why.ariaLabel = `Reason for ${id}`;
        return [
          el("code", {}, id),
          el("ul", { class: "plain" }, ...rs.map((r) => el("li", {}, `${reasonName(r.reason)}${r.details ? `: ${r.details}` : ""} (${r.network || "unknown network"}, ${date(r.created)})`))),
          date(rs[0]!.created),
          rs[0]!.linkLive ? "yes" : "no",
          el("span", { class: "row-actions" }, why,
            button("Take down", () => this.act(async () => { await this.api.resolveLinkReports(rs[0]!.linkId, true, why.value.trim()); await this.links(); }, `${id} taken down.`), "danger"),
            button("Dismiss", () => this.act(async () => { await this.api.resolveLinkReports(rs[0]!.linkId, false, why.value.trim() || "not abuse"); await this.links(); }, `Reports on ${id} dismissed.`))),
        ];
      })));
    });
  }

  private async admins(issued?: { who: string; token: string; expires: number }): Promise<void> {
    await this.act(async () => {
      const admins = await this.api.admins();
      const email = input({ type: "email", required: true });
      const name = input({ required: true });
      const role = select([["3", "support"], ["2", "operator"], ["1", "owner"]], "3");
      const result = el("div");
      const showToken = (who: string, token: string, expires: number): void => {
        const url = `${location.origin}/admin#/setup/${encodeURIComponent(token)}`;
        result.replaceChildren(el("div", { class: "card" }, el("p", {}, `Give ${who} this setup link through a trusted channel. It works once, until ${date(expires)}:`), el("p", {}, el("code", { class: "secret" }, url))));
      };
      const form = el("form", { class: "card" }, el("h2", {}, "Add an admin"), field("Email", email), field("Name", name), field("Role", role), el("button", { type: "submit" }, "Add"));
      form.addEventListener("submit", (ev) => {
        ev.preventDefault();
        void this.act(async () => {
          const r = await this.api.createAdmin(email.value.trim(), name.value.trim(), Number(role.value) as Role);
          await this.admins({ who: email.value.trim(), token: r.setupToken, expires: r.expires });
        });
      });
      this.show("Admins",
        table(["Admin", "Role", "State", "Last sign-in", ""], admins.map((a) => {
          const r = select([["3", "support"], ["2", "operator"], ["1", "owner"]], String(a.role));
          r.ariaLabel = `Role of ${a.email}`;
          r.addEventListener("change", () => void this.act(async () => { await this.api.setAdminRole(a.id, Number(r.value) as Role); }, `${a.email} is now ${roleName(Number(r.value))}.`));
          return [`${a.displayName} <${a.email}>`, r, a.disabled ? "disabled" : a.setupComplete ? "active" : "setup pending", date(a.lastLogin),
            el("span", { class: "row-actions" },
              button("New setup link", () => this.act(async () => { const t = await this.api.resetAdmin(a.id); showToken(a.email, t.setupToken, t.expires); })),
              ...(a.disabled ? [] : [button("Disable", () => this.act(async () => { await this.api.disableAdmin(a.id); await this.admins(); }, `${a.email} disabled.`), "danger")]))];
        })),
        form, result);
      if (issued) {
        showToken(issued.who, issued.token, issued.expires);
      }
    });
  }

  private async audit(): Promise<void> {
    await this.act(async () => {
      const rows = el("tbody");
      const more = el("div");
      const outcome = (o: number): string => ({ 1: "ok", 2: "denied", 3: "failed" })[o as 1 | 2 | 3] ?? String(o);
      const load = async (token: string): Promise<void> => {
        const { entries, next } = await this.api.audit(token);
        rows.append(...entries.map((e) => el("tr", {}, ...[date(e.at), e.adminId.length ? guidText(e.adminId).slice(0, 8) : "server", e.action, e.target, outcome(e.outcome), e.ipPrefix, e.details].map((c) => el("td", {}, c)))));
        more.replaceChildren(...(next ? [button("More", () => this.act(() => load(next)))] : []));
      };
      this.show("Audit trail", el("table", {}, el("thead", {}, el("tr", {}, ...["When", "Admin", "Action", "Target", "Outcome", "Network", "Details"].map((h) => el("th", { scope: "col" }, h)))), rows), more);
      await load("");
    });
  }
}

const reasonName = (r: number): string => ({ 1: "malware", 2: "phishing", 3: "illegal content", 4: "copyright", 5: "other" })[r as 1 | 2 | 3 | 4 | 5] ?? "other";

/** A link's ID from its URL (/l/&lt;id&gt;#secret) or the ID itself; the fragment is ignored. */
export function linkIdOf(text: string): Bytes {
  const t = text.trim().split("#")[0]!;
  const m = /([0-9a-f]{8}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{12})\/?$/i.exec(t);
  if (!m) {
    throw new Error("That isn't a DataSynx link or link ID.");
  }
  return fromHex(m[1]!.replace(/-/g, ""));
}

async function main(): Promise<void> {
  let api: string;
  try {
    const config = (await (await fetch("/config.json", { cache: "no-store" })).json()) as { api: string };
    api = config.api;
  } catch {
    document.getElementById("status")!.textContent = "The console's settings didn't load. Reload the page to try again.";
    return;
  }
  await new Console(new AdminApi(api)).start();
}

if (typeof document !== "undefined" && document.querySelector("main")) {
  void main();
}
