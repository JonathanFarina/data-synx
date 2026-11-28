// The admin API (datasynx.admin.v1.AdminService) over gRPC-Web, with hand-written messages (field numbers from
// admin.proto; the browser test SignInTests.AdminConsole uses them against the real API). Every call but sign-in and
// setup carries the admin session as a bearer token.
import { type Bytes } from "../formats/bytes.js";
import { call, callStream } from "../rpc/grpcweb.js";
import { type Message, Writer } from "../rpc/proto.js";

const Service = "datasynx.admin.v1.AdminService";

export enum Role {
  Unspecified = 0,
  Owner = 1,
  Operator = 2,
  Support = 3,
}

export const roleName = (r: Role): string => ({ [Role.Owner]: "owner", [Role.Operator]: "operator", [Role.Support]: "support" })[r as 1 | 2 | 3] ?? "unknown";

export enum Provider {
  S3 = 1,
  AzureBlob = 2,
  Gcs = 3,
  FileSystem = 4,
}

export const providerName = (p: number): string => ({ 1: "S3", 2: "Azure Blob", 3: "Google Cloud Storage", 4: "File system" })[p as 1 | 2 | 3 | 4] ?? "unknown";

export interface Session { token: string; expires: number; role: Role }
export interface AdminInfo { id: Bytes; email: string; displayName: string; role: Role; disabled: boolean; setupComplete: boolean; created: number; lastLogin: number }
export interface UserSummary { id: Bytes; email: string; verified: boolean; suspended: boolean; tier: string; created: number; deletesAt: number }
export interface UserDetails {
  summary: UserSummary; quotaOverride: number | null; quota: number | null; quotaBasis: number; logical: number; physical: number; devices: number;
  mfa: boolean; suspendedAt: number; lastSeen: number; profile: string; profileSource: string; writeStore: string;
  deletionRequestedAt: number; sharesPaused: number; linksPaused: number;
}
export interface UsageDay { day: string; logical: number | null; physical: number | null; upload: number; download: number; link: number }
export interface Tier { id: string; displayName: string; quota: number | null; quotaBasis: number; maxFile: number | null; retentionDays: number; accounts: number; profile: string }
export interface Flag { key: string; description: string; enabled: boolean; overridden: boolean }
export interface Store { id: string; provider: number; displayName: string; settingsJson: string; credentialKeys: string[]; version: number; disabled: boolean; lastProbe: number; lastProbeOk: boolean | null; loadError: string }
export interface ProbeStep { name: string; ok: boolean; ms: number; error: string }
export interface Probe { ok: boolean; steps: ProbeStep[] }
export interface Profile { id: string; displayName: string; writeStore: string; isDefault: boolean; tiers: number; accounts: number }
export interface AuditEntry { adminId: Bytes; action: string; target: string; outcome: number; ipPrefix: string; at: number; details: string }
export interface LinkReport { id: number; linkId: Bytes; reason: number; details: string; network: string; created: number; resolved: number; resolution: number; linkLive: boolean }
export interface Health {
  version: string; schemaVersion: number; databaseMs: number; accounts: number; emailsWaiting: number; emailsFailed: number;
  oldestWaitingEmail: number; openUploads: number; stores: Store[];
}

const optUint = (m: Message, f: number): number | null => (m.has(f) ? m.uint(f) : null);

const user = (m: Message): UserSummary => ({ id: m.bytes(1), email: m.string(2), verified: m.bool(3), suspended: m.bool(4), tier: m.string(5), created: m.int(6), deletesAt: m.int(7) });
const admin = (m: Message): AdminInfo => ({
  id: m.bytes(1), email: m.string(2), displayName: m.string(3), role: m.uint(4), disabled: m.bool(5), setupComplete: m.bool(6), created: m.int(7), lastLogin: m.int(8),
});
const tier = (m: Message): Tier => ({
  id: m.string(1), displayName: m.string(2), quota: optUint(m, 3), quotaBasis: m.uint(4), maxFile: optUint(m, 5), retentionDays: m.uint(6), accounts: m.uint(7), profile: m.string(8),
});
const store = (m: Message): Store => ({
  id: m.string(1), provider: m.uint(2), displayName: m.string(3), settingsJson: m.string(4), credentialKeys: m.repeatedBytes(5).map((b) => new TextDecoder().decode(b)),
  version: m.uint(6), disabled: m.bool(7), lastProbe: m.int(8), lastProbeOk: m.has(9) ? m.bool(9) : null, loadError: m.string(10),
});
const probe = (m: Message | null): Probe => ({
  ok: m?.bool(1) ?? false,
  steps: (m?.messages(2) ?? []).map((s) => ({ name: s.string(1), ok: s.bool(2), ms: s.uint(3), error: s.string(4) })),
});

/** The admin API as one signed-in (or signing-in) admin uses it. */
export class AdminApi {
  constructor(private readonly base: string, public token: string | null = null) {}

  private headers(): Record<string, string> {
    return this.token ? { authorization: `Bearer ${this.token}` } : {};
  }

  private rpc(method: string, w: Writer = new Writer()): Promise<Message> {
    return call(this.base, Service, method, w.finish(), undefined, this.headers());
  }

  private static session(m: Message): Session {
    return { token: m.string(1), expires: m.int(2), role: m.uint(3) };
  }

  async login(email: string, password: string, totp: string): Promise<Session> {
    return AdminApi.session(await this.rpc("Login", new Writer().string(1, email).string(2, password).string(3, totp)));
  }

  async setup(setupToken: string, password: string): Promise<{ secret: string; uri: string }> {
    const m = await this.rpc("Setup", new Writer().string(1, setupToken).string(2, password));
    return { secret: m.string(1), uri: m.string(2) };
  }

  async confirmSetup(setupToken: string, totp: string): Promise<Session> {
    return AdminApi.session(await this.rpc("ConfirmSetup", new Writer().string(1, setupToken).string(2, totp)));
  }

  async logout(): Promise<void> {
    await this.rpc("Logout");
  }

  async whoAmI(): Promise<AdminInfo> {
    return admin(await this.rpc("WhoAmI"));
  }

  async searchUsers(query: string, pageToken = ""): Promise<{ users: UserSummary[]; next: string }> {
    const m = await this.rpc("SearchUsers", new Writer().string(1, query).uint(2, 50).string(3, pageToken));
    return { users: m.messages(1).map(user), next: m.string(2) };
  }

  async user(id: Bytes): Promise<UserDetails> {
    const m = await this.rpc("GetUser", new Writer().bytes(1, id));
    return {
      summary: user(m.message(1)!), quotaOverride: optUint(m, 2), quota: optUint(m, 3), quotaBasis: m.uint(4), logical: m.uint(5), physical: m.uint(6), devices: m.uint(7),
      mfa: m.bool(8), suspendedAt: m.int(9), lastSeen: m.int(10), profile: m.string(11), profileSource: m.string(12), writeStore: m.string(13),
      deletionRequestedAt: m.int(14), sharesPaused: m.uint(15), linksPaused: m.uint(16),
    };
  }

  async usage(id: Bytes, from: string, to: string): Promise<UsageDay[]> {
    const m = await this.rpc("GetUserUsage", new Writer().bytes(1, id).string(2, from).string(3, to));
    return m.messages(1).map((d) => ({ day: d.string(1), logical: optUint(d, 2), physical: optUint(d, 3), upload: d.uint(4), download: d.uint(5), link: d.uint(6) }));
  }

  async suspend(id: Bytes, reason: string): Promise<void> {
    await this.rpc("SuspendUser", new Writer().bytes(1, id).string(2, reason));
  }

  async unsuspend(id: Bytes): Promise<void> {
    await this.rpc("UnsuspendUser", new Writer().bytes(1, id));
  }

  /** Cancels a pending account deletion, at the user's request (F-3.9); the reason goes to the audit trail. */
  async cancelDeletion(id: Bytes, reason: string): Promise<void> {
    await this.rpc("CancelUserDeletion", new Writer().bytes(1, id).string(2, reason));
  }

  async setQuotaOverride(id: Bytes, bytes: number | null): Promise<void> {
    const w = new Writer().bytes(1, id);
    if (bytes !== null) {
      w.present(2, bytes);
    }
    await this.rpc("SetQuotaOverride", w);
  }

  async setUserTier(id: Bytes, tierId: string): Promise<void> {
    await this.rpc("SetUserTier", new Writer().bytes(1, id).string(2, tierId));
  }

  async setUserProfile(id: Bytes, profileId: string): Promise<void> {
    await this.rpc("SetUserStorageProfile", new Writer().bytes(1, id).string(2, profileId));
  }

  async tiers(): Promise<Tier[]> {
    return (await this.rpc("ListTiers")).messages(1).map(tier);
  }

  async upsertTier(t: Omit<Tier, "accounts" | "profile">): Promise<void> {
    const w = new Writer().string(1, t.id).string(2, t.displayName).uint(4, t.quotaBasis).uint(6, t.retentionDays);
    if (t.quota !== null) {
      w.present(3, t.quota);
    }
    if (t.maxFile !== null) {
      w.present(5, t.maxFile);
    }
    await this.rpc("UpsertTier", w);
  }

  async deleteTier(id: string): Promise<void> {
    await this.rpc("DeleteTier", new Writer().string(1, id));
  }

  async setTierProfile(tierId: string, profileId: string): Promise<void> {
    await this.rpc("SetTierStorageProfile", new Writer().string(1, tierId).string(2, profileId));
  }

  async flags(): Promise<Flag[]> {
    return (await this.rpc("ListFeatureFlags")).messages(1).map((f) => ({ key: f.string(1), description: f.string(2), enabled: f.bool(3), overridden: f.bool(4) }));
  }

  async setFlag(key: string, enabled: boolean | null): Promise<void> {
    const w = new Writer().string(1, key);
    if (enabled !== null) {
      w.present(2, enabled);
    }
    await this.rpc("SetFeatureFlag", w);
  }

  /** The usage export, whole (CSV or JSON). */
  async exportUsage(from: string, to: string, format: "csv" | "json", account: Bytes | null): Promise<Bytes> {
    const parts = await callStream(this.base, Service, "ExportUsage", new Writer().string(1, from).string(2, to).string(3, format).bytes(4, account).finish(), this.headers());
    const chunks = parts.map((p) => p.bytes(1));
    const out = new Uint8Array(new ArrayBuffer(chunks.reduce((n, c) => n + c.length, 0)));
    let at = 0;
    for (const c of chunks) {
      out.set(c, at);
      at += c.length;
    }
    return out;
  }

  async stores(): Promise<Store[]> {
    return (await this.rpc("ListStores")).messages(1).map(store);
  }

  async addStore(id: string, provider: number, displayName: string, settingsJson: string, credentialsJson: string): Promise<{ saved: boolean; probe: Probe }> {
    const m = await this.rpc("AddStore", new Writer().string(1, id).uint(2, provider).string(3, displayName).string(4, settingsJson).string(5, credentialsJson));
    return { saved: m.bool(1), probe: probe(m.message(2)) };
  }

  async updateStore(id: string, change: { displayName?: string; settingsJson?: string; credentialsJson?: string }): Promise<{ saved: boolean; probe: Probe }> {
    const w = new Writer().string(1, id);
    if (change.displayName !== undefined) {
      w.present(2, change.displayName);
    }
    if (change.settingsJson !== undefined) {
      w.present(3, change.settingsJson);
    }
    if (change.credentialsJson !== undefined) {
      w.present(4, change.credentialsJson);
    }
    const m = await this.rpc("UpdateStore", w);
    return { saved: m.bool(1), probe: probe(m.message(2)) };
  }

  async probeStore(id: string): Promise<Probe> {
    return probe(await this.rpc("ProbeStore", new Writer().string(1, id)));
  }

  async setStoreDisabled(id: string, disabled: boolean): Promise<void> {
    await this.rpc("SetStoreDisabled", new Writer().string(1, id).bool(2, disabled));
  }

  async profiles(): Promise<Profile[]> {
    return (await this.rpc("ListStorageProfiles")).messages(1).map((p) => ({
      id: p.string(1), displayName: p.string(2), writeStore: p.string(3), isDefault: p.bool(4), tiers: p.uint(5), accounts: p.uint(6),
    }));
  }

  async upsertProfile(p: { id: string; displayName: string; writeStore: string; isDefault: boolean }): Promise<void> {
    await this.rpc("UpsertStorageProfile", new Writer().string(1, p.id).string(2, p.displayName).string(3, p.writeStore).bool(4, p.isDefault));
  }

  async deleteProfile(id: string): Promise<void> {
    await this.rpc("DeleteStorageProfile", new Writer().string(1, id));
  }

  async takedownLink(linkId: Bytes, reason: string): Promise<void> {
    await this.rpc("TakedownLink", new Writer().bytes(1, linkId).string(2, reason));
  }

  /** Open abuse reports on links, newest first (the first page; a busy queue is worked from the top). */
  async linkReports(includeResolved = false): Promise<LinkReport[]> {
    const m = await this.rpc("ListLinkReports", new Writer().bool(1, includeResolved).uint(2, 500));
    return m.messages(1).map((r) => ({
      id: r.uint(1), linkId: r.bytes(2), reason: r.uint(3), details: r.string(4), network: r.string(5), created: r.int(6), resolved: r.int(7), resolution: r.uint(8), linkLive: r.bool(9),
    }));
  }

  async resolveLinkReports(linkId: Bytes, takeDown: boolean, reason: string): Promise<void> {
    await this.rpc("ResolveLinkReports", new Writer().bytes(1, linkId).bool(2, takeDown).string(3, reason));
  }

  async admins(): Promise<AdminInfo[]> {
    return (await this.rpc("ListAdmins")).messages(1).map(admin);
  }

  async createAdmin(email: string, displayName: string, role: Role): Promise<{ id: Bytes; setupToken: string; expires: number }> {
    const m = await this.rpc("CreateAdmin", new Writer().string(1, email).string(2, displayName).uint(3, role));
    return { id: m.bytes(1), setupToken: m.string(2), expires: m.int(3) };
  }

  async setAdminRole(id: Bytes, role: Role): Promise<void> {
    await this.rpc("SetAdminRole", new Writer().bytes(1, id).uint(2, role));
  }

  async disableAdmin(id: Bytes): Promise<void> {
    await this.rpc("DisableAdmin", new Writer().bytes(1, id));
  }

  async resetAdmin(id: Bytes): Promise<{ setupToken: string; expires: number }> {
    const m = await this.rpc("ResetAdmin", new Writer().bytes(1, id));
    return { setupToken: m.string(2), expires: m.int(3) };
  }

  async audit(pageToken = ""): Promise<{ entries: AuditEntry[]; next: string }> {
    const m = await this.rpc("ListAdminAudit", new Writer().uint(1, 100).string(2, pageToken));
    return {
      entries: m.messages(1).map((e) => ({ adminId: e.bytes(1), action: e.string(2), target: e.string(3), outcome: e.uint(4), ipPrefix: e.string(5), at: e.int(6), details: e.string(7) })),
      next: m.string(2),
    };
  }

  async health(): Promise<Health> {
    const m = await this.rpc("GetSystemHealth");
    return {
      version: m.string(1), schemaVersion: m.uint(2), databaseMs: m.uint(3), accounts: m.uint(4), emailsWaiting: m.uint(5), emailsFailed: m.uint(6),
      oldestWaitingEmail: m.int(7), stores: m.messages(8).map(store), openUploads: m.uint(9),
    };
  }
}
