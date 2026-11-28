// The email verification page (F-7.5): /verify-email#<token>, where the sign-up email's link opens (App:PublicBaseUrl
// is the web host). The token is in the fragment, which browsers never send in a request, so it stays out of every log
// (D-35). The page reads it, removes it from the address bar, and posts it to the API's /api/verify-email.

/** What the attempt came to. The API doesn't say whether a bad token expired or was used (on purpose), so neither do we. */
export type Outcome = "verified" | "invalid" | "busy" | "offline" | "incomplete";

export const messages: Record<Outcome, string> = {
  verified: "Your email address is confirmed. You can close this page: DataSynx can now upload your files.",
  invalid: "This link has expired or has already been used. If your address isn't confirmed yet, ask the DataSynx app to send a new link.",
  busy: "Too many tries from your network just now. Wait a minute, then try again.",
  offline: "Couldn't reach DataSynx. Check your connection, then try again.",
  incomplete: "This link is incomplete. Open it from your email again, or copy the whole link into your browser.",
};

/** Outcomes worth another go without a new link. */
export const retryable = (o: Outcome): boolean => o === "busy" || o === "offline";

/** The token in a location's fragment (`#<token>`), or null when there's nothing that could be one. */
export function tokenFrom(hash: string): string | null {
  const token = hash.startsWith("#") ? hash.slice(1) : hash;
  return /^[A-Za-z0-9_-]{16,256}$/.test(token) ? token : null;
}

/** The API's answer as an outcome: 204 confirmed, 400 a bad token, 429 rate-limited; anything else counts as unreachable. */
export function outcomeOf(status: number): Outcome {
  if (status >= 200 && status < 300) return "verified";
  if (status === 400) return "invalid";
  if (status === 429) return "busy";
  return "offline";
}

/** Posts the token to the API. Never throws: a network failure is "offline". */
export async function verify(api: string, token: string, send: typeof fetch = fetch): Promise<Outcome> {
  try {
    const r = await send(`${api.replace(/\/$/, "")}/api/verify-email`, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify({ token }),
      cache: "no-store",
      credentials: "omit",
      referrerPolicy: "no-referrer",
    });
    return outcomeOf(r.status);
  } catch {
    return "offline";
  }
}

let api: Promise<string | null> | null = null;

/** The API's origin, from the web host's /config.json (loaded once). */
function apiOrigin(): Promise<string | null> {
  api ??= fetch("/config.json", { cache: "no-store" })
    .then(async (r) => ((await r.json()) as { api: string }).api)
    .catch(() => {
      api = null; // try again next time
      return null;
    });
  return api;
}

let attempt = 0;

/** Handles the link in the address bar: on load, and again when only its fragment changes (a link pasted into this tab). */
async function run(): Promise<void> {
  const status = document.getElementById("status")!;
  const again = document.getElementById("again") as HTMLButtonElement;
  const mine = ++attempt; // a newer link wins over a slower older one
  const show = (o: Outcome): void => {
    if (mine !== attempt) return;
    status.textContent = messages[o];
    status.dataset["outcome"] = o;
    again.hidden = !retryable(o);
  };
  const token = tokenFrom(location.hash);
  history.replaceState(null, "", location.pathname); // the token leaves the address bar (and history) at once
  if (token === null) {
    show("incomplete");
    return;
  }
  const go = async (): Promise<void> => {
    again.hidden = true;
    delete status.dataset["outcome"];
    status.textContent = "Confirming your email address…";
    const origin = await apiOrigin();
    show(origin === null ? "offline" : await verify(origin, token));
  };
  again.onclick = () => void go(); // the token stays in memory, so trying again needs no reload
  await go();
}

if (typeof document !== "undefined" && document.getElementById("status")) {
  window.addEventListener("hashchange", () => {
    if (location.hash.length > 1) void run();
  });
  void run();
}
