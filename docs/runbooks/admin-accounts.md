# Admin accounts

Admins run the service: finding and suspending users, quotas and tiers, feature flags, usage export. They are separate from end users and can never see anyone's files, names or keys (D-20, D-45). Every admin call is recorded in the admin audit trail.

## Roles

| Role | Can |
|------|-----|
| **support** | Search users; read account details (email, tier, quota, usage, devices, two-factor on/off) and daily usage. |
| **operator** | Everything support can, plus suspend or unsuspend users, set quota overrides and tiers, manage tiers, flip feature flags, export usage, and manage stores and storage profiles ([runbook](stores-and-profiles.md)). |
| **owner** | Everything, plus create, re-role, disable and reset admins, and read the admin audit trail. There is always at least one active owner. |

## Create the first owner

Run this on a machine with the server's configuration (the same `Database` settings as the API and Workers):

```bash
DataSynx.Workers create-admin --email you@example.com --name "Your Name" --role owner
```

It prints a **setup token** once (valid 24 hours) and records the creation in the admin audit trail. Treat the token like a password: give it to the new admin through a trusted channel, and never paste it into a ticket or chat.

## Complete setup (the new admin)

1. Call `Setup` with the token and a new password (at least 12 characters). The reply holds a TOTP secret and an `otpauth://` URI. Add it to an authenticator app (most can scan the URI as a QR code).
2. Call `ConfirmSetup` with the token and a current code from the app. This retires the token and signs you in.
3. From then on, `Login` needs your email, password **and** a current code. There is no way to switch two-factor off for admins.

The admin console (F-7.3) will wrap these steps in a UI.

## Everyday operations

- **More admins:** an owner calls `CreateAdmin` (email, name, role) and passes on the returned setup token.
- **Forgotten password or lost phone:** an owner calls `ResetAdmin`. This clears the password and second factor, ends the admin's sessions and returns a new setup token.
- **Someone leaves:** an owner calls `DisableAdmin`; their sessions end at once. Make someone else an owner first if they were the only one.
- **Lost every owner:** run `create-admin` on the server again.

## Restrict where admins can sign in from

Set `Admin:AllowedNetworks` to CIDR ranges (e.g. your VPN), and sign-in, setup and every admin call are refused from anywhere else:

```json
"Admin": { "AllowedNetworks": [ "10.20.0.0/16", "2001:db8:42::/48" ] }
```

Behind a reverse proxy, also set `Network:TrustedProxies`, or every caller appears to come from the proxy.

## Session limits

Admin sessions end after 30 minutes without a call (`Admin:SessionIdleTimeout`) and 12 hours after sign-in whatever happens (`Admin:SessionMaxLifetime`).
