# Security

This repository contains a **test** framework: it sends real requests to real deployments with real
credentials and writes what it saw into reports. That makes three things security-relevant.

## 1. Credentials

- Never commit secrets: no tokens, passwords or client secrets in `appsettings*.json`,
  `services.catalog.json`, `profiles/*.json`, `generator.json`, `openapi-tools.json` or tests.
- Locally they go into `.env` (git-ignored; template: `.env.example`). In CI they come from the secret
  store as `TEST_...` variables or as one `.env` secret per customer (`TEST_ENV_FILE`, see `docs/ci.md`).
- Use dedicated test accounts and clients with the smallest scope that lets the tests pass. Rotate
  them like any other credential; the framework reads them at start-up only.

## 2. Reports and logs

- Requests and responses are attached to the Allure report. Secrets are **masked by default**
  (`Reporting:MaskSecrets`): `Authorization`, cookies, API-key headers, token / password / secret
  fields in JSON and form bodies, and such query parameters. Extend the lists with
  `Reporting:SensitiveHeaders` and `Reporting:SensitiveFields` for product-specific names.
- Masking is name-based. Personal or business data in payloads is **not** recognised - for customer
  environments use `Reporting:Attachments=OnFailure` (or `None`) and `Reporting:MaxBodyChars`, and
  treat reports as confidential artifacts with a retention period.
- The Python tools mask the same header and field names in their output.

## 3. What the tests do to an environment

- API tests create, change and delete data. Run them only where that is agreed. Every test registers
  its cleanup; `CleanupFailureMode=Fail` makes leftovers visible.
- The Python smoke runner calls every operation of a contract, including `POST`/`PUT`/`DELETE`.
  Against shared or customer environments use `--read-only`.
- `IgnoreCertificateErrors` exists for local stacks with self-signed certificates. Do not enable it
  for environments reachable over a network you do not control.

## Reporting a vulnerability

Please do not open a public issue. Use the repository's private vulnerability reporting
("Security" tab -> "Report a vulnerability") or contact the maintainers directly. Include the
affected version, a description and, if possible, a minimal reproduction. You will get an answer
with the planned fix or mitigation.

## Dependencies

Dependency versions are pinned in `framework/Directory.Packages.props`; the build must be free of
NuGet vulnerability warnings (`NU190x`). The Python tools use the standard library only.
