"""
Shared library of the OpenAPI tooling in tools/.

The tools know no concrete product. Everything product-specific comes from

  - a tools config file (openapi-tools.json): output folders, example hints and
    the location of the service catalog,
  - the service catalog (services.catalog.json): the one registry of services,
    shared with the .NET tests,
  - optionally a customer profile (profiles/<name>.json, TEST_PROFILE or
    --profile): which services a deployment has, in which version, under which
    base URL, with which tenant.

The tools config is found in this order:

    --config FILE  >  $OPENAPI_TOOLS_CONFIG  >  nearest openapi-tools.json at or
    above the current directory

A config that only contains { "config": "<relative path>" } redirects to another
config file. Full reference: docs/framework/python-tooling.md.

Standard library only - no third-party dependencies.
"""

from __future__ import annotations

import json
import os
import re
import shutil
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from dataclasses import dataclass, field
from pathlib import Path
from typing import Callable, Iterable, Mapping

TOOLS_DIR = Path(__file__).resolve().parent
REPO_ROOT = TOOLS_DIR.parent

CONFIG_FILE_NAME = "openapi-tools.json"
CONFIG_ENV_VAR = "OPENAPI_TOOLS_CONFIG"
PROFILE_ENV_VAR = "TEST_PROFILE"
PROFILES_DIR_ENV_VAR = "TEST_PROFILES_DIR"
DEFAULT_PROFILES_DIR = "profiles"
DEFAULT_LIVE_SPEC_PATH = "/swagger/v1/swagger.json"
DEFAULT_TENANT_HEADER = "X-Tenant-Id"
NORMALIZE_COMMAND = ("dotnet run --project framework/src/ApiTestFramework.Generator.Cli "
                     "-- normalize <input> [<output.json>]")

EXIT_OK = 0        # everything fine
EXIT_FAILED = 1    # the tool ran and found failures / stale files / drift
EXIT_USAGE = 2     # usage, configuration or environment problem


class ToolError(Exception):
    """A usage, configuration or environment problem. Entry points print the
    message and exit with code 2 (see run_cli) - the user never sees a traceback."""


def configure_console() -> None:
    """Force UTF-8 stdout/stderr. Some tools print arrows and box-drawing
    characters, which crash with UnicodeEncodeError on legacy Windows code pages
    (cp1250/cp1252) when the console is not already UTF-8."""
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(encoding="utf-8", errors="replace")


def run_cli(main: Callable[[], int | None]) -> int:
    """Run an entry point and turn ToolError into a one-line message + exit code 2."""
    try:
        return int(main() or 0)
    except ToolError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return EXIT_USAGE
    except KeyboardInterrupt:
        return 130


# ──────────────────────────────────────────────────────────────────────────────
# .env — the same file the .NET framework reads (see docs/framework/core.md)
# ──────────────────────────────────────────────────────────────────────────────

def _parse_env_value(value: str) -> str:
    if value[:1] == "'":
        end = value.find("'", 1)
        return value[1:end] if end > 0 else value[1:]
    if value[:1] == '"':
        out, i = [], 1
        while i < len(value) and value[i] != '"':
            if value[i] == "\\" and i + 1 < len(value):
                i += 1
                out.append({"n": "\n", "r": "\r", "t": "\t"}.get(value[i], value[i]))
            else:
                out.append(value[i])
            i += 1
        return "".join(out)
    comment = value.find(" #")
    return (value[:comment] if comment >= 0 else value).strip()


def load_dotenv(environ: dict | None = None, cwd: Path | str | None = None) -> Path | None:
    """Apply a .env file to the environment without overriding variables that are already set.

    File: $TEST_ENV_FILE, else the nearest .env from the current directory upwards,
    else <repository>/.env. Returns the file used, or None.
    """
    environ = os.environ if environ is None else environ
    explicit = environ.get("TEST_ENV_FILE")
    if explicit:
        candidates = [Path(explicit)]
    else:
        start = Path(cwd).resolve() if cwd is not None else Path.cwd().resolve()
        candidates = [d / ".env" for d in (start, *start.parents)] + [REPO_ROOT / ".env"]
    path = next((p for p in candidates if p.is_file()), None)
    if path is None:
        if explicit:
            raise ToolError(f"TEST_ENV_FILE points to a missing file: {explicit}")
        return None

    for line in path.read_text(encoding="utf-8-sig").splitlines():
        line = line.strip()
        if not line or line.startswith("#"):
            continue
        if line.startswith("export "):
            line = line[len("export "):].lstrip()
        key, sep, value = line.partition("=")
        if sep and key.strip():
            environ.setdefault(key.strip(), _parse_env_value(value.strip()))
    return path


class Env:
    """Read-only snapshot of the environment with the lookups of the .NET
    configuration: TEST_<Section>__<Key>, names compared case-insensitively."""

    def __init__(self, environ: Mapping[str, str] | None = None):
        self._vars = dict(environ or {})
        self._lower = {name.lower(): (name, value) for name, value in self._vars.items()}

    def raw(self, name: str) -> str | None:
        """Value of a variable, or None when it is not set (an empty value is returned as '')."""
        if name in self._vars:
            return self._vars[name]
        hit = self._lower.get(name.lower())
        return hit[1] if hit else None

    def get(self, name: str, default: str | None = None) -> str | None:
        """Value of a variable; unset and empty both give the default."""
        value = self.raw(name)
        return value if value else default

    @staticmethod
    def setting_name(*path: str) -> str:
        return "TEST_" + "__".join(path)

    def setting(self, *path: str) -> str | None:
        """TEST_<a>__<b>__...; unset and empty both give None."""
        return self.get(self.setting_name(*path))

    def setting_raw(self, *path: str) -> str | None:
        """TEST_<a>__<b>__...; None only when the variable is not set at all."""
        return self.raw(self.setting_name(*path))

    def children(self, *path: str) -> dict[str, str]:
        """{suffix: value} of every TEST_<a>__<b>__<suffix> variable (suffix keeps its spelling)."""
        prefix = (self.setting_name(*path) + "__").lower()
        return {name[len(prefix):]: value
                for lowered, (name, value) in sorted(self._lower.items())
                if lowered.startswith(prefix) and len(name) > len(prefix)}


# ──────────────────────────────────────────────────────────────────────────────
# JSON files with comments, case-insensitive keys
# ──────────────────────────────────────────────────────────────────────────────

def _skip_insignificant(text: str, i: int) -> int:
    """Index of the next character that is neither whitespace nor part of a comment."""
    n = len(text)
    while i < n:
        if text[i] in " \t\r\n":
            i += 1
        elif text.startswith("//", i):
            while i < n and text[i] not in "\r\n":
                i += 1
        elif text.startswith("/*", i):
            end = text.find("*/", i + 2)
            i = n if end < 0 else end + 2
        else:
            break
    return i


def strip_json_comments(text: str) -> str:
    """Make the JSON dialect of the .NET configuration files plain JSON: removes
    // line comments, /* block */ comments and trailing commas. Only text outside
    string literals is touched, so "http://host" stays intact. Line numbers are kept."""
    out: list[str] = []
    i, n = 0, len(text)
    in_string = False
    while i < n:
        ch = text[i]
        if in_string:
            out.append(ch)
            if ch == "\\" and i + 1 < n:
                out.append(text[i + 1])
                i += 2
                continue
            if ch == '"':
                in_string = False
            i += 1
        elif ch == '"':
            in_string = True
            out.append(ch)
            i += 1
        elif text.startswith("//", i):
            while i < n and text[i] not in "\r\n":
                i += 1
        elif text.startswith("/*", i):
            end = text.find("*/", i + 2)
            end = n if end < 0 else end + 2
            out.append("\n" * text.count("\n", i, end))
            i = end
        elif ch == ",":
            following = _skip_insignificant(text, i + 1)
            if following < n and text[following] in "}]":
                i += 1      # trailing comma
            else:
                out.append(ch)
                i += 1
        else:
            out.append(ch)
            i += 1
    return "".join(out)


def load_json_file(path: Path | str, what: str = "file") -> object:
    """Read a JSON configuration file (comments and trailing commas allowed)."""
    path = Path(path)
    try:
        text = path.read_text(encoding="utf-8-sig")
    except OSError as exc:
        raise ToolError(f"cannot read {what} {path}: {exc.strerror or exc}") from None
    try:
        return json.loads(strip_json_comments(text))
    except json.JSONDecodeError as exc:
        raise ToolError(f"{what} {path} is not valid JSON "
                        f"(line {exc.lineno}, column {exc.colno}: {exc.msg})") from None


def ci_get(mapping: object, key: str, default: object = None) -> object:
    """mapping[key], ignoring the case of the key (the configuration files use
    PascalCase, the tools config camelCase - both spellings work everywhere)."""
    if not isinstance(mapping, dict):
        return default
    if key in mapping:
        return mapping[key]
    lowered = key.lower()
    for name, value in mapping.items():
        if isinstance(name, str) and name.lower() == lowered:
            return value
    return default


def ci_section(mapping: object, key: str) -> dict:
    value = ci_get(mapping, key)
    return value if isinstance(value, dict) else {}


def as_bool(value: object, default: bool) -> bool:
    if isinstance(value, bool):
        return value
    if isinstance(value, (int, float)):
        return bool(value)
    if isinstance(value, str) and value.strip():
        return value.strip().lower() not in ("false", "0", "no", "off")
    return default


def merge_headers(*header_maps: Mapping[str, object] | None) -> dict[str, str]:
    """Merge header maps, later maps win; names are compared case-insensitively."""
    merged: dict[str, str] = {}
    for headers in header_maps:
        for name, value in (headers or {}).items():
            for existing in [h for h in merged if h.lower() == str(name).lower()]:
                del merged[existing]
            merged[str(name)] = str(value)
    return merged


# ──────────────────────────────────────────────────────────────────────────────
# Tools config (openapi-tools.json): discovery, redirects, sections
# ──────────────────────────────────────────────────────────────────────────────

def _config_path(value: str, cwd: Path, source: str) -> Path:
    path = Path(value)
    path = path if path.is_absolute() else cwd / path
    if path.is_dir():
        path = path / CONFIG_FILE_NAME
    if not path.is_file():
        raise ToolError(f"{source} points to a missing tools config: {path}")
    return path.resolve()


def find_config_file(explicit: str | None = None, environ: Mapping[str, str] | None = None,
                     cwd: Path | str | None = None) -> Path:
    """Locate the tools config: --config, else $OPENAPI_TOOLS_CONFIG, else the
    nearest openapi-tools.json at or above the current directory."""
    environ = os.environ if environ is None else environ
    start = Path(cwd).resolve() if cwd is not None else Path.cwd().resolve()
    if explicit:
        return _config_path(explicit, start, "--config")
    if environ.get(CONFIG_ENV_VAR):
        return _config_path(environ[CONFIG_ENV_VAR], start, CONFIG_ENV_VAR)
    for directory in (start, *start.parents):
        candidate = directory / CONFIG_FILE_NAME
        if candidate.is_file():
            return candidate
    raise ToolError(
        f"no tools config found. Pass --config FILE, set {CONFIG_ENV_VAR}, or run the tool from a "
        f"directory at or below one that contains {CONFIG_FILE_NAME} "
        "(see docs/framework/python-tooling.md).")


@dataclass
class ToolsConfig:
    """The effective tools config (after following redirects)."""
    path: Path
    data: dict
    redirected_from: list[Path] = field(default_factory=list)

    @property
    def directory(self) -> Path:
        return self.path.parent

    def get(self, key: str, default: object = None) -> object:
        return ci_get(self.data, key, default)

    def section(self, key: str) -> dict:
        return ci_section(self.data, key)

    def output_dir(self, key: str, default: str) -> Path:
        return (self.directory / str(ci_get(self.section("output"), key, default))).resolve()

    @property
    def collections_dir(self) -> Path:
        return self.output_dir("collections", "collections")

    @property
    def k6_dir(self) -> Path:
        return self.output_dir("k6", "perf/k6")

    @property
    def reports_dir(self) -> Path:
        return self.output_dir("reports", "TestResults")

    @property
    def collection_name(self) -> str:
        return str(self.get("collectionName", "ApiTests"))

    @property
    def live_spec_path(self) -> str:
        return str(self.get("liveSpecPath") or DEFAULT_LIVE_SPEC_PATH)


def load_tools_config(path: Path | str) -> ToolsConfig:
    """Read a tools config, following { "config": "<relative path>" } redirects."""
    path = Path(path).resolve()
    visited: list[Path] = []
    while True:
        if path in visited:
            chain = " -> ".join(str(p) for p in (*visited, path))
            raise ToolError(f"tools config redirect loop: {chain}")
        visited.append(path)
        data = load_json_file(path, "tools config")
        if not isinstance(data, dict):
            raise ToolError(f"tools config {path} must be a JSON object")
        target = ci_get(data, "config")
        if target is None:
            return ToolsConfig(path=path, data=data, redirected_from=visited[:-1])
        if len(data) != 1 or not isinstance(target, str) or not target.strip():
            raise ToolError(
                f'tools config {path}: "config" redirects to another config file and must be '
                "the only key (a relative path)")
        redirected = path.parent / target
        if redirected.is_dir():
            redirected = redirected / CONFIG_FILE_NAME
        if not redirected.is_file():
            raise ToolError(f"tools config {path} redirects to a missing file: {redirected}")
        path = redirected.resolve()


# ──────────────────────────────────────────────────────────────────────────────
# Service catalog + customer profile
# ──────────────────────────────────────────────────────────────────────────────

@dataclass
class Service:
    name: str                       # catalog name, e.g. "BillingService"
    key: str                        # short identifier used on the CLI and in file names
    default_base_url: str           # catalog value - what the generators write
    base_url: str                   # effective value (environment / profile / catalog)
    base_url_source: str            # where base_url came from (diagnostics)
    contract_path: Path | None      # committed OpenAPI contract of the configured version
    version: str = ""
    is_auth_issuer: bool = False    # service whose register/login issues session tokens
    enabled: bool = True
    skip_reason: str = ""           # why it is not part of the run (when not enabled)
    headers: dict[str, str] = field(default_factory=dict)   # sent with every request to it
    send_tenant_header: bool = True
    spec_path: str = DEFAULT_LIVE_SPEC_PATH                 # live OpenAPI document on the service
    health_path: str = ""
    owner: str = ""
    env_var: str = ""               # base-URL variable of generated scripts (legacy configs: also an override)
    notes: list[str] = field(default_factory=list)

    @property
    def swagger_path(self) -> Path | None:
        """Former name of contract_path."""
        return self.contract_path


@dataclass
class _Registry:
    """Service definitions as written in the catalog file or a legacy tools config."""
    entries: list[tuple[str, dict, str | None]]   # (name, definition, legacy base-URL variable)
    contracts_dir: Path
    base_dir: Path                                # profiles/ lives next to the registry file
    source: Path


@dataclass
class _Profile:
    name: str = ""
    path: Path | None = None
    description: str = ""
    services: list[str] = field(default_factory=list)       # enabled set; empty = whole catalog
    services_source: str = ""
    base_url_template: str = ""
    tenant: dict = field(default_factory=dict)
    default_headers: dict = field(default_factory=dict)
    overrides: dict = field(default_factory=dict)            # Services.<Name> settings
    authentication: dict = field(default_factory=dict)


_PROFILE_NAME = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]*$")


def _load_registry(config: ToolsConfig) -> _Registry:
    catalog_ref = config.get("catalog")
    legacy = config.get("services")
    if catalog_ref is not None and legacy is not None:
        raise ToolError(f'tools config {config.path}: use either "catalog" (service catalog file) '
                        'or the legacy "services" list, not both')

    if catalog_ref is not None:
        if not isinstance(catalog_ref, str) or not catalog_ref.strip():
            raise ToolError(f'tools config {config.path}: "catalog" must be a path to the service catalog')
        catalog_path = (config.directory / catalog_ref).resolve()
        if not catalog_path.is_file():
            raise ToolError(f"service catalog not found: {catalog_path} "
                            f'("catalog" in {config.path})')
        catalog = load_json_file(catalog_path, "service catalog")
        services = ci_get(catalog, "Services")
        if not isinstance(catalog, dict) or not isinstance(services, dict):
            raise ToolError(f'service catalog {catalog_path} must be an object with a "Services" map')
        entries = []
        for name, definition in services.items():
            if not isinstance(definition, dict):
                raise ToolError(f"service catalog {catalog_path}: Services.{name} must be an object")
            entries.append((str(name), definition, None))
        contracts_dir = (catalog_path.parent / str(ci_get(catalog, "ContractsDir") or ".")).resolve()
        return _Registry(entries, contracts_dir, catalog_path.parent, catalog_path)

    if isinstance(legacy, list):
        entries = []
        for index, definition in enumerate(legacy):
            key = ci_get(definition, "key")
            if not isinstance(definition, dict) or not key:
                raise ToolError(f'tools config {config.path}: services[{index}] needs a "key"')
            name = str(ci_get(definition, "name") or key)
            env_var = str(ci_get(definition, "envVar") or f"{str(key).upper()}_BASE_URL")
            entries.append((name, definition, env_var))
        contracts_dir = (config.directory / str(config.get("swaggerDir") or "swagger")).resolve()
        return _Registry(entries, contracts_dir, config.directory, config.path)

    raise ToolError(f'tools config {config.path} registers no services: add "catalog": '
                    '"<path to services.catalog.json>" (see docs/framework/python-tooling.md)')


def list_profiles(profiles_dir: Path) -> list[str]:
    """Names of the customer profiles (files without extension) in a directory."""
    if not profiles_dir.is_dir():
        return []
    return sorted((p.stem for p in profiles_dir.glob("*.json") if p.is_file()), key=str.lower)


def _split_names(value: str) -> list[str]:
    return [part.strip() for part in re.split(r"[,;]", value) if part.strip()]


def _load_profile(name: str, registry: _Registry, env: Env) -> _Profile:
    profile = _Profile()
    name = (name or "").strip()
    if name:
        if not _PROFILE_NAME.match(name):
            raise ToolError(f"invalid customer profile name '{name}': use letters, digits, "
                            "'.', '_' and '-' only")
        configured_dir = env.get(PROFILES_DIR_ENV_VAR)
        profiles_dir = Path(configured_dir) if configured_dir else Path(DEFAULT_PROFILES_DIR)
        if not profiles_dir.is_absolute():
            profiles_dir = registry.base_dir / profiles_dir
        profiles_dir = profiles_dir.resolve()
        path = profiles_dir / f"{name}.json"
        if not path.is_file():
            available = ", ".join(list_profiles(profiles_dir)) or "(none)"
            raise ToolError(
                f"customer profile '{name}' was not found: {path} does not exist. "
                f"Available profiles: {available}. Check {PROFILE_ENV_VAR} / --profile and "
                f"{PROFILES_DIR_ENV_VAR}.")
        data = load_json_file(path, "customer profile")
        if not isinstance(data, dict):
            raise ToolError(f"customer profile {path} must be a JSON object")
        section = ci_section(data, "Profile")
        listed = ci_get(section, "Services") or []
        if isinstance(listed, str):
            listed = _split_names(listed)
        if not isinstance(listed, list):
            raise ToolError(f"customer profile {path}: Profile.Services must be a list of service names")
        profile = _Profile(
            name=name, path=path,
            description=str(ci_get(section, "Description") or ""),
            services=[str(item) for item in listed],
            services_source=f"customer profile '{name}'",
            base_url_template=str(ci_get(section, "BaseUrlTemplate") or ""),
            tenant=ci_section(data, "Tenant"),
            default_headers=ci_section(data, "DefaultHeaders"),
            overrides=ci_section(data, "Services"),
            authentication=ci_section(data, "Authentication"))

    # the same overrides the .NET configuration accepts from the environment
    env_services = env.setting("Profile", "Services")
    if env_services:
        profile.services = _split_names(env_services)
        profile.services_source = Env.setting_name("Profile", "Services")
    env_template = env.setting("Profile", "BaseUrlTemplate")
    if env_template:
        profile.base_url_template = env_template
    return profile


def _expand_template(template: str, **values: str) -> str:
    for placeholder, value in values.items():
        template = re.sub(re.escape("{" + placeholder + "}"), lambda _: value, template,
                          flags=re.IGNORECASE)
    return template


def _resolve_services(config: ToolsConfig, registry: _Registry, profile: _Profile, env: Env,
                      tenant_value: str) -> dict[str, Service]:
    known = {name.lower(): name for name, _, _ in registry.entries}
    if len(known) != len(registry.entries):
        raise ToolError(f"{registry.source}: service names must be unique (case-insensitive)")

    def unknown(names: Iterable[str], where: str) -> None:
        missing = [n for n in names if n.lower() not in known]
        if missing:
            raise ToolError(
                f"{where} lists service(s) not in the catalog: {', '.join(missing)}. "
                f"Known services: {', '.join(sorted(known.values(), key=str.lower)) or '(none)'}.")

    unknown(profile.services, f"{profile.services_source} (Profile.Services)")
    unknown(profile.overrides, f"customer profile '{profile.name}' (Services)")
    in_profile = {n.lower() for n in profile.services}

    services: dict[str, Service] = {}
    for name, definition, legacy_env in registry.entries:
        overlay = ci_section(profile.overrides, name)

        def pick(setting: str, default: object = None) -> object:
            value = ci_get(overlay, setting)
            return value if value is not None else ci_get(definition, setting, default)

        key = str(ci_get(definition, "Key") or name.lower())
        if key.lower() in (k.lower() for k in services):
            raise ToolError(f"{registry.source}: services must not share the key '{key}'")

        # ── enabled? ──
        enabled, reason = True, ""
        if not as_bool(ci_get(definition, "Enabled"), True):
            enabled, reason = False, "disabled in the service catalog (Enabled=false)"
        if ci_get(overlay, "Enabled") is not None:
            enabled = as_bool(ci_get(overlay, "Enabled"), True)
            reason = "" if enabled else f"disabled in customer profile '{profile.name}'"
        env_enabled = env.setting("Services", name, "Enabled")
        if env_enabled is not None:
            enabled = as_bool(env_enabled, True)
            reason = "" if enabled else f"disabled ({Env.setting_name('Services', name, 'Enabled')}={env_enabled})"
        if enabled and in_profile and name.lower() not in in_profile:
            enabled, reason = False, f"not part of {profile.services_source}"

        # ── base URL: legacy tool variable > TEST_Services__<Name>__BaseUrl > profile > template > catalog ──
        default_base_url = str(ci_get(definition, "BaseUrl") or "")
        candidates = [
            (env.get(legacy_env) if legacy_env else None, f"environment variable {legacy_env}"),
            (env.setting("Services", name, "BaseUrl"),
             f"environment variable {Env.setting_name('Services', name, 'BaseUrl')}"),
            (ci_get(overlay, "BaseUrl"), f"customer profile '{profile.name}'"),
            (_expand_template(profile.base_url_template, service=name, key=key,
                              tenant=tenant_value, profile=profile.name)
             if profile.base_url_template else None, "Profile.BaseUrlTemplate"),
            (default_base_url, "service catalog"),
        ]
        base_url, source = next(((str(v), s) for v, s in candidates if v), ("", "not configured"))

        # ── version -> contract ──
        version = str(env.setting("Services", name, "Version") or pick("Version") or "")
        contracts = {**ci_section(definition, "Contracts"), **ci_section(overlay, "Contracts")}
        contract = pick("Contract") or ci_get(definition, "swagger")
        notes: list[str] = []
        if version and contracts:
            versioned = ci_get(contracts, version)
            if versioned:
                contract = versioned
            else:
                notes.append(f"version '{version}' has no entry in Contracts "
                             f"[{', '.join(sorted(contracts))}] - using the default contract")
        contract_path = (registry.contracts_dir / str(contract)).resolve() if contract else None
        if contract_path is None and enabled:
            enabled, reason = False, "no contract registered"

        services[key] = Service(
            name=name, key=key,
            default_base_url=default_base_url,
            base_url=base_url.rstrip("/"), base_url_source=source,
            contract_path=contract_path, version=version,
            is_auth_issuer=as_bool(ci_get(definition, "AuthIssuer"), False),
            enabled=enabled, skip_reason=reason,
            headers=merge_headers(ci_section(definition, "Headers"), ci_section(overlay, "Headers"),
                                  env.children("Services", name, "Headers")),
            send_tenant_header=as_bool(
                env.setting("Services", name, "SendTenantHeader") or pick("SendTenantHeader"), True),
            spec_path=str(pick("SpecPath") or config.live_spec_path),
            health_path=str(pick("HealthPath") or ""),
            owner=str(pick("Owner") or ""),
            env_var=legacy_env or re.sub(r"\W", "_", key.upper()) + "_BASE_URL",
            notes=notes)
    return services


# ──────────────────────────────────────────────────────────────────────────────
# Example hints (property name -> sample value)
# ──────────────────────────────────────────────────────────────────────────────

class ExampleHints:
    """Name-based sample values for generated payloads.

    A hint applies to a property whose name contains the hint key
    (case-insensitive) and whose schema type fits the hint value. The longest
    matching key wins, so "stockQuantity" beats "quantity". Product-specific
    values come from "exampleHints" in the tools config; only the neutral
    fallbacks below live in code (a configured key replaces a built-in one)."""

    BUILT_IN: tuple[tuple[str, object], ...] = (
        ("email", "qa.tester@example.com"),
        ("password", "P@ssw0rd_123!"),
        ("username", "qa_tester"),
        ("description", "Generated by tools/openapi_common.py"),
        ("name", "Sample Name"),
    )

    def __init__(self, configured: Mapping[str, object] | None = None):
        hints: dict[str, object] = {}
        for key, value in (configured or {}).items():
            if not isinstance(value, (str, int, float)):     # bool is an int
                raise ToolError(f'exampleHints.{key}: the sample value must be a string, '
                                "number or boolean")
            hints[str(key).lower()] = value
        for key, value in self.BUILT_IN:
            hints.setdefault(key, value)
        # longest key first; equal lengths keep their order (configured before built-in)
        self._hints = sorted(hints.items(), key=lambda item: -len(item[0]))

    @staticmethod
    def _fits(value: object, schema_type_name: str) -> bool:
        if schema_type_name == "boolean":
            return isinstance(value, bool)
        if isinstance(value, bool):
            return False
        if schema_type_name == "string":
            return isinstance(value, str)
        if schema_type_name == "integer":
            return isinstance(value, int)
        if schema_type_name == "number":
            return isinstance(value, (int, float))
        return False

    def lookup(self, prop_name: str, schema_type_name: str) -> tuple[bool, object]:
        """(found, value) for a property name and a JSON schema type."""
        lowered = (prop_name or "").lower()
        for key, value in self._hints:
            if key in lowered and self._fits(value, schema_type_name):
                return True, value
        return False, None


# ──────────────────────────────────────────────────────────────────────────────
# Context: config + catalog + profile + environment, resolved once per run
# ──────────────────────────────────────────────────────────────────────────────

@dataclass
class ToolsContext:
    config: ToolsConfig
    services: dict[str, Service]          # whole catalog by key, in catalog order
    env: Env
    hints: ExampleHints
    registry_path: Path                   # the catalog file (or the legacy tools config)
    contracts_dir: Path
    profile_name: str = ""
    profile_description: str = ""
    profile_path: Path | None = None
    profile_authentication: dict = field(default_factory=dict)
    tenant_header: str = DEFAULT_TENANT_HEADER
    tenant_value: str = ""
    default_headers: dict[str, str] = field(default_factory=dict)

    def enabled_services(self) -> list[Service]:
        return [s for s in self.services.values() if s.enabled]

    def auth_issuer(self) -> Service | None:
        return next((s for s in self.services.values() if s.is_auth_issuer), None)

    def find_service(self, selector: str) -> Service | None:
        """A service by key or name (case-insensitive)."""
        wanted = selector.strip().lower()
        return next((s for s in self.services.values()
                     if wanted in (s.key.lower(), s.name.lower())), None)

    def select_services(self, selectors: Iterable[str] | None) -> list[Service]:
        """Services named by --service values (repeatable, comma-separated; key or
        name), in catalog order. No selector = the whole catalog."""
        wanted = [part for value in (selectors or []) for part in _split_names(value)]
        if not wanted:
            return list(self.services.values())
        chosen: list[Service] = []
        for selector in wanted:
            service = self.find_service(selector)
            if service is None:
                known = ", ".join(f"{s.key} ({s.name})" for s in self.services.values())
                raise ToolError(f"unknown service '{selector}'. Known services: {known or '(none)'}")
            if service not in chosen:
                chosen.append(service)
        return [s for s in self.services.values() if s in chosen]

    def headers_for(self, service: Service) -> dict[str, str]:
        """Headers every request to the service carries: default headers, the
        service's own headers and - unless one of them already sets it - the tenant header."""
        headers = merge_headers(self.default_headers, service.headers)
        if (self.tenant_value and service.send_tenant_header
                and self.tenant_header.lower() not in (h.lower() for h in headers)):
            headers[self.tenant_header] = self.tenant_value
        return headers

    def require_base_urls(self, services: Iterable[Service]) -> None:
        """Fail early (exit 2) when a service that is about to be called has no usable base URL."""
        for service in services:
            if not service.base_url:
                raise ToolError(
                    f"service {service.name} has no base URL: set BaseUrl in the catalog, "
                    f"{Env.setting_name('Services', service.name, 'BaseUrl')} or Profile.BaseUrlTemplate")
            if urllib.parse.urlsplit(service.base_url).scheme not in ("http", "https"):
                raise ToolError(f"service {service.name} has an invalid base URL "
                                f"'{service.base_url}' (expected http(s)://host[:port])")

    def describe_profile(self) -> str:
        if not self.profile_name:
            return "no customer profile - whole catalog"
        suffix = f" - {self.profile_description}" if self.profile_description else ""
        return f"customer profile '{self.profile_name}'{suffix}"

    def load_all(self, services: Iterable[Service] | None = None
                 ) -> list[tuple[Service, dict, list["Endpoint"]]]:
        """(service, spec, endpoints) of the given services (default: every
        catalog service that has a contract)."""
        if services is None:
            services = [s for s in self.services.values() if s.contract_path is not None]
        out = []
        for service in services:
            spec = load_spec(service)
            out.append((service, spec, extract_endpoints(spec)))
        return out


def load_context(config_path: str | None = None, profile: str | None = None,
                 environ: Mapping[str, str] | None = None, cwd: Path | str | None = None,
                 catalog_only: bool = False) -> ToolsContext:
    """Resolve config, catalog, customer profile and environment overrides.

    environ=None uses the process environment plus the .env file; passing a
    mapping makes the call hermetic (no .env, nothing read from os.environ).
    catalog_only=True is what the generators use: the whole catalog exactly as
    committed - no profile, no TEST_* overrides - so their output is deterministic.
    """
    if environ is None:
        load_dotenv()
        environ = os.environ
    config = load_tools_config(find_config_file(config_path, environ, cwd))
    registry = _load_registry(config)

    env = Env({} if catalog_only else environ)
    profile_name = "" if catalog_only else (profile or env.get(PROFILE_ENV_VAR) or "")
    loaded = _load_profile(profile_name, registry, env)

    tenant_config = config.section("tenant")
    tenant_header = str(env.setting("Tenant", "HeaderName") or ci_get(loaded.tenant, "HeaderName")
                        or ci_get(tenant_config, "headerName") or DEFAULT_TENANT_HEADER)
    tenant_value = str(env.setting("Tenant", "Value") or ci_get(loaded.tenant, "Value")
                       or ci_get(tenant_config, "value") or "")

    hints = config.get("exampleHints")
    if hints is not None and not isinstance(hints, dict):
        raise ToolError(f'tools config {config.path}: "exampleHints" must be an object '
                        "(property name -> sample value)")

    return ToolsContext(
        config=config,
        services=_resolve_services(config, registry, loaded, env, tenant_value),
        env=env,
        hints=ExampleHints(hints),
        registry_path=registry.source,
        contracts_dir=registry.contracts_dir,
        profile_name=loaded.name,
        profile_description=loaded.description,
        profile_path=loaded.path,
        profile_authentication=loaded.authentication,
        tenant_header=tenant_header,
        tenant_value=tenant_value,
        default_headers=merge_headers(config.section("defaultHeaders"), loaded.default_headers,
                                      env.children("DefaultHeaders")))


def add_common_arguments(parser, profile: bool = True, service: bool = True) -> None:
    """--config / --profile / --service, spelled the same in every tool."""
    parser.add_argument(
        "--config", metavar="FILE",
        help=f"tools config (default: ${CONFIG_ENV_VAR}, else the nearest {CONFIG_FILE_NAME} "
             "at or above the current directory)")
    if profile:
        parser.add_argument(
            "--profile", metavar="NAME",
            help=f"customer profile profiles/<NAME>.json (default: ${PROFILE_ENV_VAR}; "
                 "none = whole catalog)")
    if service:
        parser.add_argument(
            "--service", action="append", default=[], metavar="KEY",
            help="limit the run to these services (key or name); repeat the flag "
                 "or separate values with commas")


# ──────────────────────────────────────────────────────────────────────────────
# Spec loading / endpoint extraction
# ──────────────────────────────────────────────────────────────────────────────

HTTP_METHODS = ("get", "post", "put", "patch", "delete", "head", "options")
READ_ONLY_METHODS = ("GET", "HEAD", "OPTIONS")


@dataclass
class Endpoint:
    path: str
    method: str                       # upper-case: GET, POST, ...
    operation_id: str
    tag: str
    parameters: list[dict]            # raw OpenAPI parameter objects (resolved)
    request_body_schema: dict | None  # resolved JSON schema of request body
    request_body_ref: str | None      # original $ref name, e.g. "CreateItemRequest"
    responses: dict[int, dict | None] # status -> resolved response schema (or None)
    requires_auth: bool

    @property
    def success_status(self) -> int | None:
        codes = sorted(c for c in self.responses if 200 <= c < 300)
        return codes[0] if codes else None

    @property
    def path_params(self) -> list[dict]:
        return [p for p in self.parameters if p.get("in") == "path"]


def parse_openapi_json(text: str, origin: str) -> dict:
    """Parse an OpenAPI document. The tools read JSON only; YAML documents have
    to be converted once with the generator CLI."""
    try:
        document = json.loads(text.lstrip("﻿"))
    except json.JSONDecodeError as exc:
        raise ToolError(
            f"{origin} is not JSON (line {exc.lineno}, column {exc.colno}: {exc.msg}). "
            "The Python tools read OpenAPI documents as JSON only - convert YAML with: "
            f"{NORMALIZE_COMMAND}") from None
    if not isinstance(document, dict):
        raise ToolError(f"{origin} is not an OpenAPI document (expected a JSON object)")
    return document


def load_spec(service: Service) -> dict:
    """The committed contract of a service (the one of its configured version)."""
    path = service.contract_path
    if path is None:
        raise ToolError(f"service {service.name} has no contract registered in the catalog")
    if path.suffix.lower() in (".yaml", ".yml"):
        raise ToolError(
            f"contract of {service.name} is a YAML file ({path}). The Python tools read OpenAPI "
            f"documents as JSON only - convert it with: {NORMALIZE_COMMAND} "
            "and register the JSON file in the catalog.")
    if not path.is_file():
        version = f" (version {service.version})" if service.version else ""
        raise ToolError(f"contract of {service.name}{version} not found: {path}")
    try:
        text = path.read_text(encoding="utf-8-sig")
    except OSError as exc:
        raise ToolError(f"cannot read contract of {service.name} ({path}): "
                        f"{exc.strerror or exc}") from None
    return parse_openapi_json(text, f"contract of {service.name} ({path})")


def resolve_ref(spec: dict, ref: str) -> dict:
    """Resolve a local '#/components/schemas/X' style reference."""
    if not isinstance(ref, str) or not ref.startswith("#"):
        raise ToolError(f"unsupported $ref '{ref}': only local references (#/...) are resolved")
    node: object = spec
    for part in ref[1:].strip("/").split("/"):
        part = part.replace("~1", "/").replace("~0", "~")
        if not isinstance(node, dict) or part not in node:
            raise ToolError(f"unresolvable $ref '{ref}'")
        node = node[part]
    if not isinstance(node, dict):
        raise ToolError(f"$ref '{ref}' does not point to an object")
    return node


def schema_type(schema: object) -> str | None:
    """The JSON type a schema declares. OpenAPI 3.1 allows a list such as
    ["string", "null"]: the first entry that is not "null" counts."""
    if not isinstance(schema, dict):
        return None
    declared = schema.get("type")
    if isinstance(declared, list):
        declared = next((t for t in declared if t != "null"), None)
    return declared if isinstance(declared, str) else None


def _is_null_schema(schema: object) -> bool:
    return isinstance(schema, dict) and schema.get("type") == "null"


def is_nullable(schema: object) -> bool:
    """nullable: true (OpenAPI 3.0), "null" in the type list or a null alternative (3.1)."""
    if not isinstance(schema, dict):
        return False
    if schema.get("nullable") is True:
        return True
    declared = schema.get("type")
    if declared == "null" or (isinstance(declared, list) and "null" in declared):
        return True
    return any(_is_null_schema(option)
               for keyword in ("oneOf", "anyOf") for option in schema.get(keyword) or [])


def resolve_schema(spec: dict, schema: dict | None, _depth: int = 0) -> dict | None:
    """Follow $ref and unwrap oneOf/anyOf/allOf one level so callers always see a
    concrete schema: the first non-null alternative of oneOf/anyOf, the merged
    parts of allOf."""
    if schema is None:
        return None
    if not isinstance(schema, dict) or _depth > 32:    # boolean schemas, reference loops
        return {}
    if "$ref" in schema:
        return resolve_schema(spec, resolve_ref(spec, schema["$ref"]), _depth + 1)
    for keyword in ("oneOf", "anyOf"):
        options = schema.get(keyword)
        if options:
            concrete = [o for o in options if not _is_null_schema(o)]
            resolved = dict(schema)
            if concrete:
                resolved.update(resolve_schema(spec, concrete[0], _depth + 1) or {})
            if len(concrete) != len(options):
                resolved["nullable"] = True
            return resolved
    if schema.get("allOf"):
        merged: dict = {}
        properties: dict = {}
        required: list = []
        own = {k: v for k, v in schema.items() if k != "allOf"}
        for part in [resolve_schema(spec, p, _depth + 1) or {} for p in schema["allOf"]] + [own]:
            for key, value in part.items():
                if key == "properties" and isinstance(value, dict):
                    properties.update(value)
                elif key == "required" and isinstance(value, list):
                    required += [name for name in value if name not in required]
                else:
                    merged[key] = value
        if properties:
            merged["properties"] = properties
        if required:
            merged["required"] = required
        return merged
    return schema


def ref_name(schema: dict | None) -> str | None:
    if schema and "$ref" in schema:
        return schema["$ref"].rsplit("/", 1)[-1]
    return None


def json_content_schema(content: object) -> dict | None:
    """The schema of the JSON representation in a `content` map: application/json,
    else the first media type that mentions json."""
    if not isinstance(content, dict):
        return None
    media = content.get("application/json")
    if media is None:
        media = next((value for name, value in content.items() if "json" in str(name).lower()), None)
    schema = media.get("schema") if isinstance(media, dict) else None
    return schema if isinstance(schema, dict) else None


def operation_requires_auth(spec: dict, operation: dict) -> bool:
    """Effective security of an operation: its own `security` when present, else
    the document-level one. An explicit empty list - or an empty requirement
    object in the list - means anonymous access."""
    security = operation.get("security")
    if security is None:
        security = spec.get("security")
    if not security:
        return False
    return not any(requirement == {} for requirement in security)


def extract_endpoints(spec: dict) -> list[Endpoint]:
    endpoints: list[Endpoint] = []

    for path, path_item in (spec.get("paths") or {}).items():
        if not isinstance(path_item, dict):
            continue
        for method in HTTP_METHODS:
            op = path_item.get(method)
            if not isinstance(op, dict):
                continue

            params = [
                resolve_schema(spec, p) if "$ref" in p else p
                for p in (op.get("parameters") or []) + (path_item.get("parameters") or [])
            ]

            body_schema_raw = json_content_schema((op.get("requestBody") or {}).get("content"))

            responses: dict[int, dict | None] = {}
            for code_str, resp in (op.get("responses") or {}).items():
                try:
                    code = int(code_str)
                except ValueError:
                    continue
                if isinstance(resp, dict) and "$ref" in resp:
                    resp = resolve_ref(spec, resp["$ref"])
                resp_schema = json_content_schema((resp or {}).get("content"))
                responses[code] = resolve_schema(spec, resp_schema) if resp_schema else None

            endpoints.append(Endpoint(
                path=path,
                method=method.upper(),
                operation_id=op.get("operationId")
                             or f"{method}_{path.strip('/').replace('/', '_')}",
                tag=(op.get("tags") or ["Default"])[0],
                parameters=params,
                request_body_schema=resolve_schema(spec, body_schema_raw),
                request_body_ref=ref_name(body_schema_raw),
                responses=responses,
                requires_auth=operation_requires_auth(spec, op),
            ))

    return endpoints


# ──────────────────────────────────────────────────────────────────────────────
# Example payload generation (schema → realistic JSON)
# ──────────────────────────────────────────────────────────────────────────────

_NO_HINTS = ExampleHints()


def example_value(spec: dict, schema: dict | None, prop_name: str = "",
                  depth: int = 0, hints: ExampleHints | None = None) -> object:
    """Generate a realistic example value for a schema node."""
    if schema is None or depth > 8:
        return None
    schema = resolve_schema(spec, schema) or {}
    hints = hints or _NO_HINTS

    if "const" in schema:
        return schema["const"]
    if "enum" in schema and schema["enum"]:
        return next((v for v in schema["enum"] if v is not None), schema["enum"][0])
    if "default" in schema:
        return schema["default"]
    if "example" in schema:
        return schema["example"]
    if isinstance(schema.get("examples"), list) and schema["examples"]:
        return schema["examples"][0]

    stype = schema_type(schema)
    sformat = schema.get("format", "")

    if stype == "object" or (stype is None and "properties" in schema):
        return {
            name: example_value(spec, prop, name, depth + 1, hints)
            for name, prop in (schema.get("properties") or {}).items()
        }
    if stype == "array":
        return [example_value(spec, schema.get("items"), prop_name, depth + 1, hints)]
    if stype == "string":
        if sformat == "date-time":
            return "2026-01-01T12:00:00Z"
        if sformat == "uuid":
            return "00000000-0000-0000-0000-000000000001"
        found, value = hints.lookup(prop_name, "string")
        return value if found else "sample-string"
    if stype == "integer":
        found, value = hints.lookup(prop_name, "integer")
        return value if found else 1
    if stype == "number":
        found, value = hints.lookup(prop_name, "number")
        return value if found else 10.5
    if stype == "boolean":
        found, value = hints.lookup(prop_name, "boolean")
        return value if found else True
    return None


def example_body(spec: dict, endpoint: Endpoint, hints: ExampleHints | None = None) -> dict | None:
    """Generate an example JSON request body for an endpoint, or None."""
    if endpoint.request_body_schema is None:
        return None
    value = example_value(spec, endpoint.request_body_schema, hints=hints)
    return value if isinstance(value, dict) else None


def example_param_value(spec: dict, param: dict, hints: ExampleHints | None = None) -> object:
    return example_value(spec, param.get("schema"), param.get("name", ""), hints=hints)


# ──────────────────────────────────────────────────────────────────────────────
# Auth flow discovery (which endpoint issues tokens, where the token lives)
# ──────────────────────────────────────────────────────────────────────────────

@dataclass
class AuthFlow:
    register_endpoint: Endpoint | None
    login_endpoint: Endpoint | None
    token_json_path: list[str]   # e.g. ["token", "accessToken"]


def _find_token_path(spec: dict, schema: dict | None,
                     path: list[str] | None = None, depth: int = 0) -> list[str] | None:
    """Walk a response schema looking for a string property named *accessToken*
    (or, failing that, *token*). Returns the JSON property path to it."""
    if schema is None or depth > 6:
        return None
    schema = resolve_schema(spec, schema) or {}
    path = path or []
    props = schema.get("properties") or {}
    for target in ("accesstoken", "token"):
        for name, prop in props.items():
            resolved = resolve_schema(spec, prop) or {}
            if name.lower() == target and schema_type(resolved) == "string":
                return path + [name]
    for name, prop in props.items():
        found = _find_token_path(spec, prop, path + [name], depth + 1)
        if found:
            return found
    return None


def discover_auth_flow(spec: dict, endpoints: list[Endpoint]) -> AuthFlow:
    register = next((e for e in endpoints
                     if e.method == "POST" and "register" in e.path.lower()), None)
    login = next((e for e in endpoints
                  if e.method == "POST" and "login" in e.path.lower()), None)
    token_path: list[str] = []
    for ep in (login, register):
        if ep is None or ep.success_status is None:
            continue
        found = _find_token_path(spec, ep.responses.get(ep.success_status))
        if found:
            token_path = found
            break
    return AuthFlow(register_endpoint=register, login_endpoint=login,
                    token_json_path=token_path or ["token", "accessToken"])


# ──────────────────────────────────────────────────────────────────────────────
# Resource / dependency helpers
# ──────────────────────────────────────────────────────────────────────────────

_VERSION_SEGMENT = re.compile(r"^v\d+(\.\d+)*$", re.IGNORECASE)


def resource_of(path: str) -> str:
    """The resource a path belongs to: its first concrete segment after an
    optional `api` prefix and version segments - 'items' for /items/{id},
    /api/items/{id} and /api/v2/items/{id}."""
    segments = [s for s in path.strip("/").split("/") if s and not s.startswith("{")]
    rest = list(segments)
    while rest and (rest[0].lower() == "api" or _VERSION_SEGMENT.match(rest[0])):
        rest.pop(0)
    if rest:
        return rest[0].lower()
    return (segments[-1] if segments else "root").lower()


def singular(resource: str) -> str:
    return resource[:-1] if resource.endswith("s") else resource


_FOREIGN_KEY_RE = re.compile(r"^(\w+?)Id$")


def foreign_key_resource(field_name: str) -> str | None:
    """'parentId' → 'parents' (the resource pool that can satisfy it)."""
    m = _FOREIGN_KEY_RE.match(field_name)
    if not m or m.group(1).lower() in ("", "id"):
        return None
    return m.group(1).lower() + "s"


def find_foreign_keys(value: object, path: tuple = ()) -> list[tuple[tuple, str, str]]:
    """Locate foreign-key fields at any depth of an example payload — nested
    objects and arrays included (e.g. lines[0].parentId).

    Returns [(path, field_name, pool)] where path addresses the field
    (dict keys / list indices) and pool is the resource that satisfies it."""
    found: list[tuple[tuple, str, str]] = []
    if isinstance(value, dict):
        for key, child in value.items():
            pool = foreign_key_resource(key)
            if pool and not isinstance(child, (dict, list)):
                found.append((path + (key,), key, pool))
            else:
                found.extend(find_foreign_keys(child, path + (key,)))
    elif isinstance(value, list):
        for index, child in enumerate(value):
            found.extend(find_foreign_keys(child, path + (index,)))
    return found


def set_at_path(value: object, path: tuple, new_value: object) -> None:
    """Assign new_value at a path produced by find_foreign_keys()."""
    for part in path[:-1]:
        value = value[part]  # type: ignore[index]
    value[path[-1]] = new_value  # type: ignore[index]


def find_payload_field(param_name: str, payload: object) -> tuple | None:
    """Find the payload field corresponding to a path param, searching nested
    objects too: exact (case-insensitive) name match first, then substring
    ('email' → 'contactEmail'). Returns the key path, or None."""
    name = param_name.lower()

    def walk(node: object, path: tuple, exact: bool) -> tuple | None:
        if not isinstance(node, dict):
            return None
        for key, child in node.items():
            if not isinstance(child, (dict, list)) and (
                    key.lower() == name if exact else name in key.lower()):
                return path + (key,)
        for key, child in node.items():
            hit = walk(child, path + (key,), exact)
            if hit:
                return hit
        return None

    return walk(payload, (), True) or walk(payload, (), False)


def get_at_path(value: object, path: tuple) -> object:
    for part in path:
        value = value[part]  # type: ignore[index]
    return value


CRUD_ORDER = {"POST": 0, "GET": 1, "PUT": 2, "PATCH": 3, "DELETE": 4}


def crud_sort_key(endpoint: Endpoint) -> tuple:
    """Sort endpoints into a natural CRUD execution order:
    create first, reads next, updates, deletes last; shallow paths first."""
    return (
        CRUD_ORDER.get(endpoint.method, 9),
        endpoint.path.count("{"),
        len(endpoint.path),
        endpoint.path,
    )


# ──────────────────────────────────────────────────────────────────────────────
# Generated files: write, or compare with what is on disk (--check)
# ──────────────────────────────────────────────────────────────────────────────

def display_path(path: Path | str) -> str:
    """A path relative to the current directory when it lies below it (stable, short
    console output), else the absolute path."""
    try:
        relative = os.path.relpath(path)
    except ValueError:              # different drive on Windows
        return str(path)
    if relative.split(os.sep)[0] == os.pardir:
        return str(Path(path).resolve())
    return relative.replace(os.sep, "/")


def _normalize_newlines(text: str) -> str:
    return text.replace("\r\n", "\n")


def stale_generated_files(files: Mapping[Path, str],
                          owned_dirs: Iterable[Path] = ()) -> list[tuple[Path, str]]:
    """Compare generated content with the files on disk.

    Returns [(path, reason)] for every file that is missing or differs, and for
    files inside a generator-owned directory that would not be generated any
    more. Line endings are compared as LF so a CRLF checkout is not stale."""
    problems: list[tuple[Path, str]] = []
    for path in sorted(files):
        if not path.is_file():
            problems.append((path, "missing"))
            continue
        on_disk = path.read_bytes().decode("utf-8", errors="replace")
        if _normalize_newlines(on_disk) != _normalize_newlines(files[path]):
            problems.append((path, "differs"))
    for directory in owned_dirs:
        if directory.is_dir():
            for path in sorted(p for p in directory.rglob("*") if p.is_file()):
                if path not in files:
                    problems.append((path, "not generated any more"))
    return problems


def write_generated_files(files: Mapping[Path, str], owned_dirs: Iterable[Path] = ()) -> None:
    """Write generated content. Generator-owned directories are recreated so
    files of removed operations or services disappear."""
    for directory in owned_dirs:
        if directory.exists():
            shutil.rmtree(directory)
    for path in sorted(files):
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(files[path], encoding="utf-8")


def report_stale(tool: str, problems: list[tuple[Path, str]], total: int) -> int:
    """Console output and exit code of a generator's --check run."""
    if not problems:
        print(f"[check] {tool}: {total} generated file(s) are up to date")
        return EXIT_OK
    for path, reason in problems:
        print(f"[check] stale: {display_path(path)} ({reason})")
    print(f"[check] {tool}: {len(problems)} of the generated files are stale - "
          f"run tools/{tool} and commit the result")
    return EXIT_FAILED


# ──────────────────────────────────────────────────────────────────────────────
# Secret masking
# ──────────────────────────────────────────────────────────────────────────────

class SecretMasker:
    """Keeps credentials out of console output and report files: known secret
    values, values of sensitive JSON properties / form parameters and the value
    part of `Bearer xyz` style headers are replaced with ***."""

    MASK = "***"
    SENSITIVE_HEADERS = ("authorization", "proxy-authorization", "cookie", "set-cookie",
                         "x-api-key", "api-key", "x-auth-token")
    SENSITIVE_FIELDS = ("password", "newpassword", "oldpassword", "currentpassword",
                        "confirmpassword", "passwd", "pwd", "secret", "clientsecret", "token",
                        "accesstoken", "refreshtoken", "idtoken", "apikey", "privatekey",
                        "authorization")

    _JSON_FIELD = re.compile(r'"([A-Za-z0-9_\-]+)"(\s*:\s*)"((?:[^"\\]|\\.)*)"')
    _FORM_FIELD = re.compile(r'(?<![A-Za-z0-9_\-])([A-Za-z0-9_\-]+)=([^&\s"\']+)')
    _SCHEME_VALUE = re.compile(r'\b(Bearer|Basic|Token)\s+[A-Za-z0-9._~+/=\-]{6,}')

    def __init__(self, secrets: Iterable[str | None] = (), headers: Iterable[str] = ()):
        self._secrets: list[str] = []
        self._headers = {h.lower() for h in (*self.SENSITIVE_HEADERS, *headers) if h}
        for secret in secrets:
            self.add(secret)

    def add(self, secret: str | None) -> None:
        """Register a secret value (token, key, password) to be masked wherever it appears."""
        if secret and len(secret) >= 4 and secret not in self._secrets:
            self._secrets.append(secret)
            self._secrets.sort(key=len, reverse=True)

    def add_header(self, name: str | None) -> None:
        if name:
            self._headers.add(name.lower())

    @classmethod
    def is_sensitive_field(cls, name: object) -> bool:
        normalized = re.sub(r"[_\-]", "", str(name)).lower()
        return normalized in cls.SENSITIVE_FIELDS

    def is_sensitive_header(self, name: object) -> bool:
        return str(name).lower() in self._headers

    def mask(self, text: object) -> str:
        text = "" if text is None else str(text)
        for secret in self._secrets:
            text = text.replace(secret, self.MASK)
        text = self._JSON_FIELD.sub(
            lambda m: f'"{m.group(1)}"{m.group(2)}"{self.MASK}"'
            if self.is_sensitive_field(m.group(1)) and m.group(3) else m.group(0), text)
        text = self._FORM_FIELD.sub(
            lambda m: f"{m.group(1)}={self.MASK}"
            if self.is_sensitive_field(m.group(1)) else m.group(0), text)
        return self._SCHEME_VALUE.sub(lambda m: f"{m.group(1)} {self.MASK}", text)

    def mask_header(self, name: str, value: object) -> str:
        """Mask a header value, keeping the scheme of 'Bearer xyz' style values."""
        value = "" if value is None else str(value)
        if not value or not self.is_sensitive_header(name):
            return self.mask(value)
        scheme, space, rest = value.partition(" ")
        return f"{scheme} {self.MASK}" if space and rest and len(scheme) <= 20 else self.MASK

    def mask_headers(self, headers: Mapping[str, object]) -> dict[str, str]:
        return {name: self.mask_header(name, value) for name, value in headers.items()}

    def mask_json(self, value: object) -> object:
        """A copy of a JSON-like structure that is safe to write to a report."""
        if isinstance(value, dict):
            return {key: (self.MASK if self.is_sensitive_field(key) and child not in (None, "")
                          and not isinstance(child, (dict, list))
                          else self.mask_json(child))
                    for key, child in value.items()}
        if isinstance(value, list):
            return [self.mask_json(item) for item in value]
        if isinstance(value, str):
            return self.mask(value)
        return value


# ──────────────────────────────────────────────────────────────────────────────
# Minimal HTTP client (urllib)
# ──────────────────────────────────────────────────────────────────────────────

DEFAULT_TIMEOUT_SECONDS = 15


@dataclass
class HttpResponse:
    status: int
    body: object | None     # parsed JSON, or None
    raw: str
    elapsed_ms: int


def is_loopback_host(host: str | None) -> bool:
    host = (host or "").strip("[]").lower()
    return host in ("localhost", "::1") or host.endswith(".localhost") or host.startswith("127.")


_DIRECT_OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def open_url(request: urllib.request.Request, timeout: float = DEFAULT_TIMEOUT_SECONDS):
    """urlopen that never routes loopback traffic through a proxy: HTTP(S)_PROXY
    is honoured for remote hosts only (a mock or local stack must be reached directly)."""
    if is_loopback_host(urllib.parse.urlsplit(request.full_url).hostname):
        return _DIRECT_OPENER.open(request, timeout=timeout)
    return urllib.request.urlopen(request, timeout=timeout)


def http_request(method: str, url: str, body: object | None = None,
                 headers: Mapping[str, str] | None = None,
                 form: Mapping[str, str] | None = None,
                 timeout: float = DEFAULT_TIMEOUT_SECONDS) -> HttpResponse:
    """Send a request with a JSON body (or a form) and return status + parsed body.
    HTTP error statuses are returned, connection problems raise URLError/OSError."""
    data: bytes | None = None
    request_headers = {"Accept": "application/json"}
    if form is not None:
        data = urllib.parse.urlencode(form).encode()
        request_headers["Content-Type"] = "application/x-www-form-urlencoded"
    elif body is not None:
        data = json.dumps(body).encode()
        request_headers["Content-Type"] = "application/json"
    request_headers = merge_headers(request_headers, headers)

    req = urllib.request.Request(url, data=data, method=method, headers=request_headers)
    started = time.monotonic()
    try:
        with open_url(req, timeout) as resp:
            raw = resp.read().decode("utf-8", errors="replace")
            status = resp.status
    except urllib.error.HTTPError as exc:
        raw = exc.read().decode("utf-8", errors="replace")
        status = exc.code
    elapsed_ms = int((time.monotonic() - started) * 1000)

    parsed: object | None = None
    if raw.strip():
        try:
            parsed = json.loads(raw)
        except json.JSONDecodeError:
            parsed = None
    return HttpResponse(status=status, body=parsed, raw=raw, elapsed_ms=elapsed_ms)


# ──────────────────────────────────────────────────────────────────────────────
# Authentication (modes and variables match the .NET side: Authentication:Mode)
# ──────────────────────────────────────────────────────────────────────────────

AUTH_MODES = {
    "sessiontoken": "SessionToken", "tokenprovider": "SessionToken", "jwt": "SessionToken",
    "statictoken": "StaticToken",
    "oauth2clientcredentials": "OAuth2ClientCredentials", "oauth2": "OAuth2ClientCredentials",
    "apikey": "ApiKey",
    "none": "None",
}
SECRET_AUTH_KEYS = ("token", "apikey", "clientsecret", "password", "secret")


@dataclass
class AuthSettings:
    mode: str = "SessionToken"
    header_name: str = "Authorization"
    scheme: str = "Bearer"
    token: str = field(default="", repr=False)           # StaticToken - environment only
    api_key: str = field(default="", repr=False)         # ApiKey - environment only
    token_url: str = ""                                  # OAuth2ClientCredentials
    client_id: str = ""
    client_secret: str = field(default="", repr=False)   # environment only
    scope: str = ""
    audience: str = ""
    token_headers: dict[str, str] = field(default_factory=dict)   # extra headers of the token request

    def header_value(self, credential: str) -> str:
        if self.mode == "ApiKey" or not self.scheme:
            return credential
        return f"{self.scheme} {credential}"

    def describe(self) -> str:
        """One line for the console - never contains a credential."""
        if self.mode == "None":
            return "None (no credentials sent)"
        placeholder = SecretMasker.MASK if self.mode == "ApiKey" or not self.scheme \
            else f"{self.scheme} {SecretMasker.MASK}"
        return f"{self.mode} (header {self.header_name}: {placeholder})"


def resolve_auth_settings(ctx: ToolsContext) -> AuthSettings:
    """Authentication of the run: TEST_Authentication__* > the profile's
    Authentication section > "auth" in the tools config. Secrets (token, API key,
    client secret) are read from the environment only."""
    config_auth = ctx.config.section("auth")
    for key in config_auth:
        if re.sub(r"[_\-]", "", str(key)).lower() in SECRET_AUTH_KEYS:
            raise ToolError(
                f'tools config {ctx.config.path}: "auth.{key}" is a secret and must not be stored '
                "in a file - set it in the environment (TEST_Authentication__...)")
    profile_auth = ctx.profile_authentication
    profile_oauth = ci_section(profile_auth, "OAuth2")
    env = ctx.env

    def setting(config_key: str, *env_path: str, profile_section: dict | None = None,
                profile_key: str | None = None) -> str:
        section = profile_auth if profile_section is None else profile_section
        value = (env.setting("Authentication", *env_path)
                 or ci_get(section, profile_key or env_path[-1])
                 or ci_get(config_auth, config_key))
        return str(value) if value else ""

    mode_name = setting("mode", "Mode") or "SessionToken"
    if mode_name.lower() == "custom":
        raise ToolError("authentication mode 'Custom' is a .NET provider type and cannot be used by "
                        "the Python tools - run them with TEST_Authentication__Mode=StaticToken and "
                        "TEST_Authentication__Token")
    mode = AUTH_MODES.get(mode_name.lower())
    if mode is None:
        raise ToolError(f"unknown authentication mode '{mode_name}'. Supported: SessionToken, "
                        "StaticToken, OAuth2ClientCredentials, ApiKey, None")

    header_name = setting("headerName", "HeaderName")
    if mode == "ApiKey" and header_name in ("", "Authorization"):
        header_name = "X-Api-Key"
    scheme_env = env.setting_raw("Authentication", "Scheme")
    scheme_file = ci_get(profile_auth, "Scheme")
    if scheme_file is None:
        scheme_file = ci_get(config_auth, "scheme")
    scheme = scheme_env if scheme_env is not None else (
        str(scheme_file) if scheme_file is not None else "Bearer")

    settings = AuthSettings(
        mode=mode,
        header_name=header_name or "Authorization",
        scheme=scheme.strip(),
        token=env.setting("Authentication", "Token") or "",
        api_key=env.setting("Authentication", "ApiKey") or "",
        client_id=setting("clientId", "OAuth2", "ClientId", profile_section=profile_oauth),
        client_secret=env.setting("Authentication", "OAuth2", "ClientSecret") or "",
        scope=setting("scope", "OAuth2", "Scope", profile_section=profile_oauth),
        audience=setting("audience", "OAuth2", "Audience", profile_section=profile_oauth))

    if mode == "OAuth2ClientCredentials":
        token_url = setting("tokenUrl", "OAuth2", "TokenUrl", profile_section=profile_oauth)
        issuer_name = setting("service", "OAuth2", "Service", profile_section=profile_oauth)
        if not token_url and issuer_name:
            issuer = ctx.find_service(issuer_name)
            if issuer is None:
                raise ToolError(f"authentication: token service '{issuer_name}' is not in the catalog")
            if not issuer.base_url:
                raise ToolError(f"authentication: token service '{issuer.name}' has no base URL")
            token_path = setting("tokenPath", "OAuth2", "TokenPath",
                                 profile_section=profile_oauth) or "/connect/token"
            token_url = issuer.base_url.rstrip("/") + "/" + token_path.lstrip("/")
        settings.token_url = token_url
        settings.token_headers = merge_headers(
            ci_section(profile_oauth, "Headers"), env.children("Authentication", "OAuth2", "Headers"))
    return settings


@dataclass
class AuthOutcome:
    ok: bool
    label: str                                   # what was done - safe to print
    header: tuple[str, str] | None = None        # (name, value) to send, None = anonymous
    detail: str = ""                             # failure detail - already masked
    elapsed_ms: int = 0
    service: Service | None = None               # service that issued the token
    requested: bool = False                      # True when a token request was sent


def _missing_credential(mode: str, variable: str) -> ToolError:
    return ToolError(f"authentication mode {mode} needs {variable} in the environment "
                     "(secrets are never read from files)")


def authenticate(ctx: ToolsContext, settings: AuthSettings, masker: SecretMasker,
                 role: str | None = None, user_prefix: str = "smoke",
                 timeout: float = DEFAULT_TIMEOUT_SECONDS) -> AuthOutcome:
    """Obtain the authentication header of the run according to the mode."""
    masker.add_header(settings.header_name)

    if settings.mode == "None":
        return AuthOutcome(True, "authentication mode None - no credentials sent")

    if settings.mode == "StaticToken":
        if not settings.token:
            raise _missing_credential("StaticToken", "TEST_Authentication__Token")
        masker.add(settings.token)
        return AuthOutcome(True, "static token from TEST_Authentication__Token",
                           (settings.header_name, settings.header_value(settings.token)))

    if settings.mode == "ApiKey":
        if not settings.api_key:
            raise _missing_credential("ApiKey", "TEST_Authentication__ApiKey")
        masker.add(settings.api_key)
        return AuthOutcome(True, "API key from TEST_Authentication__ApiKey",
                           (settings.header_name, settings.api_key))

    if settings.mode == "OAuth2ClientCredentials":
        return _oauth2_client_credentials(ctx, settings, masker, timeout)

    return _session_token(ctx, settings, masker, role, user_prefix, timeout)


def _oauth2_client_credentials(ctx: ToolsContext, settings: AuthSettings, masker: SecretMasker,
                               timeout: float) -> AuthOutcome:
    if not settings.token_url:
        raise ToolError("authentication mode OAuth2ClientCredentials needs a token endpoint: set "
                        'TEST_Authentication__OAuth2__TokenUrl, or "auth": { "service": "<catalog '
                        'service>", "tokenPath": "/connect/token" } in the tools config')
    if not settings.client_id:
        raise _missing_credential("OAuth2ClientCredentials", "TEST_Authentication__OAuth2__ClientId")
    if not settings.client_secret:
        raise _missing_credential("OAuth2ClientCredentials",
                                  "TEST_Authentication__OAuth2__ClientSecret")
    masker.add(settings.client_secret)

    form = {"grant_type": "client_credentials",
            "client_id": settings.client_id,
            "client_secret": settings.client_secret}
    if settings.scope:
        form["scope"] = settings.scope
    if settings.audience:
        form["audience"] = settings.audience
    headers = merge_headers({ctx.tenant_header: ctx.tenant_value} if ctx.tenant_value else None,
                            settings.token_headers)
    label = f"acquire token via POST {settings.token_url} (client credentials)"
    try:
        resp = http_request("POST", settings.token_url, form=form, headers=headers, timeout=timeout)
    except (urllib.error.URLError, OSError) as exc:
        return AuthOutcome(False, label, detail=masker.mask(f"{settings.token_url} unreachable: {exc}"),
                           requested=True)

    token = resp.body.get("access_token") if isinstance(resp.body, dict) else None
    if 200 <= resp.status < 300 and isinstance(token, str) and token:
        masker.add(token)
        return AuthOutcome(True, label, (settings.header_name, settings.header_value(token)),
                           elapsed_ms=resp.elapsed_ms, requested=True)
    problem = "response has no access_token" if 200 <= resp.status < 300 else f"HTTP {resp.status}"
    return AuthOutcome(False, label, detail=masker.mask(f"{problem}: {resp.raw[:300]}"),
                       elapsed_ms=resp.elapsed_ms, requested=True)


def _session_token(ctx: ToolsContext, settings: AuthSettings, masker: SecretMasker,
                   role: str | None, user_prefix: str, timeout: float) -> AuthOutcome:
    """Register a unique user via the auth issuer and capture the token. When
    role is given it is written to the register payload's role field (if the
    schema has one), e.g. to reach admin-only endpoints."""
    issuer = ctx.auth_issuer()
    if issuer is None:
        return AuthOutcome(True, "no auth-issuer service in the catalog - running unauthenticated")
    if not issuer.enabled:
        raise ToolError(
            f"authentication mode SessionToken needs the token issuer {issuer.name}, which is "
            f"{issuer.skip_reason}. Enable it or choose another mode (TEST_Authentication__Mode).")
    spec = load_spec(issuer)
    endpoints = extract_endpoints(spec)
    flow = discover_auth_flow(spec, endpoints)
    register = flow.register_endpoint or flow.login_endpoint
    if register is None:
        return AuthOutcome(True, f"{issuer.name} has no register/login operation - "
                                 "running unauthenticated")

    body = example_body(spec, register, ctx.hints) or {}
    uniq = uuid.uuid4().hex[:10]
    for key in body:
        if "username" in key.lower():
            body[key] = f"{user_prefix}_{uniq}"
        elif "email" in key.lower():
            body[key] = f"{user_prefix}_{uniq}@example.com"
        elif role and key.lower() == "role":
            body[key] = role

    url = issuer.base_url + register.path
    label = f"acquire token via POST {register.path}"
    try:
        resp = http_request("POST", url, body, headers=ctx.headers_for(issuer), timeout=timeout)
    except (urllib.error.URLError, OSError) as exc:
        return AuthOutcome(False, f"acquire token via {register.path}",
                           detail=f"{url} unreachable: {exc}", service=issuer, requested=True)

    node: object = resp.body
    for part in flow.token_json_path:
        node = node.get(part) if isinstance(node, dict) else None
    if resp.status in (200, 201) and isinstance(node, str) and node:
        masker.add(node)
        return AuthOutcome(True, label, (settings.header_name, settings.header_value(node)),
                           elapsed_ms=resp.elapsed_ms, service=issuer, requested=True)
    return AuthOutcome(False, label, detail=masker.mask(f"HTTP {resp.status}: {resp.raw[:300]}"),
                       elapsed_ms=resp.elapsed_ms, service=issuer, requested=True)
