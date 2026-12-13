#!/usr/bin/env python3
"""资源包结构、安全边界与 SHA-256 一致性自检脚本（仅标准库，无外部依赖）。

用法：
  py scripts/validate-repo-packs.py --repo <dir> [--verify-sha]
  py scripts/validate-repo-packs.py --assets-dir src/TV/Assets/RepoPacks --verify-sha
  py scripts/validate-repo-packs.py --pack packs/<id>
  py scripts/validate-repo-packs.py --zip dist/<id>-v<x.y.z>.zip [--manifest manifest.json --verify-sha]

退出码：0 全部通过；1 存在错误。
"""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
import zipfile
from pathlib import Path, PurePosixPath

MAX_MANIFEST_BYTES = 2 * 1024 * 1024
MAX_ZIP_BYTES = 32 * 1024 * 1024
MAX_ENTRY_BYTES = 4 * 1024 * 1024
MAX_UNCOMPRESSED_BYTES = 64 * 1024 * 1024
MAX_ENTRIES = 1024
ALLOWED_SUFFIXES = {".json", ".js", ".md", ".txt"}
ID_PATTERN = re.compile(r"^[A-Za-z0-9_-]{1,64}$")
VERSION_PATTERN = re.compile(r"^\d+\.\d+\.\d+$")
SHA_PATTERN = re.compile(r"^[0-9a-fA-F]{64}$")
KINDS = {"alias", "js", "cms", "bili-preset", "info"}


def load_json(path: Path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def safe_relative_name(value: object) -> PurePosixPath | None:
    if not isinstance(value, str) or not value or "\x00" in value or "\\" in value or ":" in value:
        return None
    if value.startswith("/"):
        return None
    path = PurePosixPath(value)
    if any(part in ("", ".", "..") for part in path.parts):
        return None
    return path


def read_zip_entry(archive: zipfile.ZipFile, info: zipfile.ZipInfo, remaining: int,
                   capture: bool = False) -> tuple[int, bytes]:
    chunks: list[bytes] = []
    total = 0
    limit = min(MAX_ENTRY_BYTES, MAX_MANIFEST_BYTES) if info.filename == "pack.json" else MAX_ENTRY_BYTES
    with archive.open(info, "r") as source:
        while True:
            chunk = source.read(64 * 1024)
            if not chunk:
                break
            total += len(chunk)
            if total > limit or total > remaining:
                raise ValueError(f"实际解压字节超限：{info.filename}")
            if capture:
                chunks.append(chunk)
    return total, b"".join(chunks)


def file_sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as source:
        for chunk in iter(lambda: source.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


class Report:
    def __init__(self) -> None:
        self.errors: list[str] = []
        self.warnings: list[str] = []

    def error(self, message: str) -> None:
        self.errors.append(message)

    def warn(self, message: str) -> None:
        self.warnings.append(message)

    def finish(self) -> int:
        for warning in self.warnings:
            print(f"[警告] {warning}")
        for error in self.errors:
            print(f"[错误] {error}")
        if self.errors:
            print(f"未通过：{len(self.errors)} 个错误，{len(self.warnings)} 个警告")
            return 1
        print(f"通过（{len(self.warnings)} 个警告）")
        return 0


def check_pack_json(pack_json: dict, source: str, report: Report, advanced: bool = False) -> str:
    if not isinstance(pack_json, dict):
        report.error(f"{source}: pack.json 根节点必须为对象")
        return ""
    for field in ("matchHosts", "matchRepositoryUrls", "matchUrlKeywords", "matchSiteApis"):
        value = pack_json.get(field)
        if value is not None and (not isinstance(value, list) or not all(isinstance(item, str) and item.strip() for item in value)):
            report.error(f"{source}: {field} 必须为非空字符串数组")
    fingerprints = pack_json.get("repositoryFingerprints")
    if fingerprints is not None and (not isinstance(fingerprints, list) or not all(isinstance(item, str) and SHA_PATTERN.fullmatch(item) for item in fingerprints)):
        report.error(f"{source}: repositoryFingerprints 必须为 SHA-256 字符串数组")
    pack_id = str(pack_json.get("id") or "")
    if not ID_PATTERN.fullmatch(pack_id):
        report.error(f"{source}: id 「{pack_id}」不合法（1-64 个 ASCII 字母/数字/连字符/下划线）")
    version = str(pack_json.get("version") or "")
    if not VERSION_PATTERN.fullmatch(version.strip().lstrip("vV")):
        report.error(f"{source}: version 「{version}」需为主.次.修订三段数字")
    if not str(pack_json.get("name") or "").strip():
        report.error(f"{source}: 缺少 name")

    if "restrictToRepository" in pack_json and not isinstance(pack_json["restrictToRepository"], bool):
        report.error(f"{source}: restrictToRepository 必须为布尔值")
    restrict = pack_json.get("restrictToRepository") is True
    hosts = pack_json.get("matchHosts") or []
    if restrict and not (hosts or pack_json.get("repositoryFingerprints") or pack_json.get("matchRepositoryUrls")):
        report.error(f"{source}: restrictToRepository=true 但未声明 matchHosts / repositoryFingerprints / matchRepositoryUrls")

    lives = pack_json.get("lives")
    if lives is not None:
        if not isinstance(lives, list):
            report.error(f"{source}: lives 必须为数组")
        else:
            for idx, live in enumerate(lives):
                if not isinstance(live, dict) or not (str(live.get("url") or "").strip() or live.get("channels")):
                    report.error(f"{source} lives[{idx}]: 直播条目缺少 url 或 channels")

    sites = pack_json.get("sites") or []
    if not isinstance(sites, list):
        report.error(f"{source}: sites 必须为数组")
        sites = []
    seen_keys: dict[str, str] = {}
    for index, rule in enumerate(sites):
        where = f"{source} sites[{index}]"
        if not isinstance(rule, dict):
            report.error(f"{where}: 规则必须为对象")
            continue
        key = str(rule.get("key") or "")
        api = str(rule.get("api") or "")
        if not key and not api:
            report.error(f"{where}: 规则缺少 key 和 api，至少填写一项")
        if key:
            if key in seen_keys:
                report.error(f"{where}: key 「{key}」在本包内重复（sites[{seen_keys[key]}]）")
            else:
                seen_keys[key] = str(index)
        kind = str(rule.get("kind") or "").lower()
        if kind not in KINDS | ({"protocol"} if advanced else set()):
            report.error(f"{where}: kind 「{rule.get('kind')}」不受支持（可选 {sorted(KINDS)}）")
            continue
        requires = rule.get("requires")
        if requires is not None and (not isinstance(requires, list) or not all(isinstance(capability, str) and capability for capability in requires)):
            report.error(f"{where}: requires 必须为字符串数组")
            requires = []
        if advanced and not requires:
            report.error(f"{where}: 扩展规则必须声明非空 requires 能力列表")
        reuse_identities = rule.get("reuseIdentities")
        if reuse_identities is not None and (
            not isinstance(reuse_identities, list)
            or "rule-reuse-v1" not in (requires or [])
            or not all(isinstance(identity, str) and SHA_PATTERN.fullmatch(identity) for identity in reuse_identities)
        ):
            report.error(f"{where}: 共享规则必须声明 rule-reuse-v1 和有效的 SHA-256 站点身份")
        protocol = rule.get("protocol")
        if kind == "protocol" and (
            "http-json-v1" not in (requires or [])
            or not isinstance(protocol, dict)
            or not isinstance(protocol.get("requests"), dict)
        ):
            report.error(f"{where}: 声明式协议缺少 http-json-v1 能力或 requests")
        if kind == "js":
            script = str(rule.get("scriptFile") or "")
            if not script:
                report.error(f"{where}: js 规则缺少 scriptFile")
            elif safe_relative_name(script) is None:
                report.error(f"{where}: scriptFile 必须是安全 POSIX 相对路径：{script}")
        elif kind == "alias":
            if not str(rule.get("aliasApi") or "").strip():
                report.error(f"{where}: alias 规则缺少 aliasApi")
        elif kind == "cms":
            if not str(rule.get("endpoint") or "").strip():
                report.error(f"{where}: cms 规则缺少 endpoint")
        elif kind == "info":
            if not str(rule.get("message") or "").strip():
                report.warn(f"{where}: info 规则建议填写 message")
        pref = rule.get("preferredFlag")
        if pref is not None and not isinstance(pref, str):
            report.error(f"{where}: preferredFlag 必须为字符串")

    extension = pack_json.get("extensions")
    if extension is not None and not isinstance(extension, dict):
        report.error(f"{source}: extensions 必须为对象")
    elif extension and not advanced:
        if type(extension.get("schemaVersion")) is not int or extension.get("schemaVersion") != 1:
            report.error(f"{source}: extensions.schemaVersion 必须为整数 1")
        else:
            check_pack_json(
                {**pack_json, "sites": extension.get("sites", []), "extensions": None},
                source + " extensions",
                report,
                True,
            )
    return pack_id


def check_pack_directory(pack_dir: Path, report: Report) -> dict:
    pack_json_path = pack_dir / "pack.json"
    if not pack_json_path.is_file():
        report.error(f"{pack_dir}: 缺少 pack.json")
        return {}
    try:
        pack_json = load_json(pack_json_path)
    except (OSError, ValueError) as exc:
        report.error(f"{pack_json_path}: 读取或解析失败（{exc}）")
        return {}
    pack_id = check_pack_json(pack_json, str(pack_json_path), report)
    if not isinstance(pack_json, dict):
        return {}

    directory_name = pack_dir.name
    if pack_id and pack_id != directory_name:
        report.warn(f"{pack_dir}: 目录名 {directory_name} 与 pack.json id {pack_id} 不一致")

    raw_sites = pack_json.get("sites") or []
    all_rules = [rule for rule in raw_sites if isinstance(rule, dict)] if isinstance(raw_sites, list) else []
    ext = pack_json.get("extensions") or {}
    if isinstance(ext, dict) and isinstance(ext.get("sites"), list):
        all_rules.extend(rule for rule in ext["sites"] if isinstance(rule, dict))
    for script_rule in all_rules:
        if str(script_rule.get("kind") or "").lower() != "js":
            continue
        script = str(script_rule.get("scriptFile") or "")
        safe_script = safe_relative_name(script)
        if not safe_script:
            continue
        if not (pack_dir / safe_script.as_posix()).is_file():
            report.error(f"{pack_dir}: scriptFile 「{script}」在包目录中不存在")

    for child in sorted(pack_dir.rglob("*")):
        if child.is_symlink():
            report.error(f"{child}: 不允许符号链接或联接点")
        elif child.is_file() and child.suffix.lower() not in ALLOWED_SUFFIXES:
            report.error(f"{child}: 目录源文件扩展名 {child.suffix} 不在允许列表（发布 ZIP 会被客户端拒绝）")
    return pack_json


def check_zip(zip_path: Path, report: Report) -> dict | None:
    size = zip_path.stat().st_size
    if size > MAX_ZIP_BYTES:
        report.error(f"{zip_path}: ZIP 超过 32 MiB 上限（{size} 字节）")
    sha256 = file_sha256(zip_path)
    print(f"[信息] {zip_path.name}: {size} 字节, sha256={sha256}")
    pack_json = None
    try:
        with zipfile.ZipFile(zip_path) as archive:
            infos = archive.infolist()
            names = archive.namelist()
            if len(infos) > MAX_ENTRIES:
                report.error(f"{zip_path}: 条目数超过 1024")
            root_pack = "pack.json" in names
            if not root_pack:
                report.error(f"{zip_path}: ZIP 根目录未直接包含 pack.json")
            remaining = MAX_UNCOMPRESSED_BYTES
            seen: set[str] = set()
            pack_bytes: bytes | None = None
            for info in infos:
                normalized = info.filename.rstrip("/")
                identity = normalized.casefold()
                if identity in seen:
                    report.error(f"{zip_path}: 重复或大小写冲突条目 {info.filename}")
                seen.add(identity)
                relative = safe_relative_name(normalized)
                if not normalized:
                    continue
                if relative is None:
                    report.error(f"{zip_path}: 可疑路径 {info.filename!r}")
                    continue
                if info.is_dir():
                    continue
                suffix = relative.suffix.lower()
                if suffix not in ALLOWED_SUFFIXES:
                    report.error(f"{zip_path}: 条目扩展名 {suffix or '(无)'} 不在允许列表：{info.filename}")
                try:
                    consumed, payload = read_zip_entry(archive, info, remaining, info.filename == "pack.json")
                    remaining -= consumed
                    if info.filename == "pack.json":
                        pack_bytes = payload
                except (ValueError, OSError, RuntimeError, NotImplementedError, zipfile.BadZipFile) as exc:
                    report.error(f"{zip_path}: 实际解压校验失败（{exc}）")
                    break
            if root_pack and pack_bytes is not None:
                try:
                    pack_json = json.loads(pack_bytes.decode("utf-8-sig"))
                    check_pack_json(pack_json, f"{zip_path}!pack.json", report)
                    if isinstance(pack_json, dict):
                        expected = f"{pack_json.get('id')}-v{pack_json.get('version')}.zip"
                        if zip_path.name != expected:
                            report.warn(f"{zip_path}: 文件名建议为 {expected}")
                except ValueError as exc:
                    report.error(f"{zip_path}!pack.json: 解析失败（{exc}）")
            raw_sites = (pack_json or {}).get("sites") or [] if isinstance(pack_json, dict) else []
            all_rules = [rule for rule in raw_sites if isinstance(rule, dict)] if isinstance(raw_sites, list) else []
            ext = pack_json.get("extensions") if isinstance(pack_json, dict) else None
            if isinstance(ext, dict) and isinstance(ext.get("sites"), list):
                all_rules.extend(rule for rule in ext["sites"] if isinstance(rule, dict))
            for script_rule in all_rules:
                if str(script_rule.get("kind") or "").lower() != "js":
                    continue
                script = str(script_rule.get("scriptFile") or "")
                if script and (safe_relative_name(script) is None or script not in names):
                    report.error(f"{zip_path}: scriptFile 「{script}」不在 ZIP 内或路径不安全")
    except (zipfile.BadZipFile, OSError) as exc:
        report.error(f"{zip_path}: 不是有效的 ZIP（{exc}）")
        return None
    return {"sha256": sha256, "size": size, "pack": pack_json}


def hosts_or_keywords(entry: dict) -> bool:
    return bool(
        entry.get("matchHosts")
        or entry.get("matchUrlKeywords")
        or entry.get("matchSiteApis")
        or entry.get("repositoryFingerprints")
        or entry.get("matchRepositoryUrls")
    )


def check_manifest(manifest_path: Path, report: Report) -> list[dict]:
    try:
        if manifest_path.stat().st_size > MAX_MANIFEST_BYTES:
            report.error(f"{manifest_path}: 清单超过 2 MiB")
            return []
        raw = manifest_path.read_bytes()
    except OSError as exc:
        report.error(f"{manifest_path}: 读取失败（{exc}）")
        return []
    if len(raw) > MAX_MANIFEST_BYTES:
        report.error(f"{manifest_path}: 清单超过 2 MiB")
    try:
        manifest = json.loads(raw.decode("utf-8-sig"))
    except ValueError as exc:
        report.error(f"{manifest_path}: JSON 解析失败（{exc}）")
        return []
    if not isinstance(manifest, dict):
        report.error(f"{manifest_path}: 清单根节点必须为对象")
        return []
    if type(manifest.get("schemaVersion")) is not int or manifest.get("schemaVersion") != 1:
        report.error(f"{manifest_path}: schemaVersion 必须为整数 1")
    entries = manifest.get("packs")
    if not isinstance(entries, list) or not entries:
        report.error(f"{manifest_path}: 缺少 packs 数组")
        return []
    seen_ids: set[str] = set()
    for index, entry in enumerate(entries):
        where = f"{manifest_path} packs[{index}]"
        if not isinstance(entry, dict):
            report.error(f"{where}: 条目必须为对象")
            continue
        for field in ("matchHosts", "matchRepositoryUrls", "matchUrlKeywords", "matchSiteApis", "repositoryFingerprints", "repositorySignature"):
            value = entry.get(field)
            if value is not None and (not isinstance(value, list) or not all(isinstance(item, str) and item for item in value)):
                report.error(f"{where}: {field} 必须为字符串数组")
        pack_id = str(entry.get("id") or "")
        if not ID_PATTERN.fullmatch(pack_id):
            report.error(f"{where}: id 「{pack_id}」不合法")
        elif pack_id.lower() in seen_ids:
            report.error(f"{where}: id 「{pack_id}」重复")
        else:
            seen_ids.add(pack_id.lower())
        if not VERSION_PATTERN.fullmatch(str(entry.get("version") or "").strip().lstrip("vV")):
            report.error(f"{where}: version 无效")
        if not SHA_PATTERN.fullmatch(str(entry.get("sha256") or "")):
            report.error(f"{where}: sha256 必须为 64 位十六进制")
        download_url = str(entry.get("downloadUrl") or "")
        if not download_url.startswith("https://"):
            report.error(f"{where}: downloadUrl 必须是公开 HTTPS 地址")
        if not hosts_or_keywords(entry):
            report.error(f"{where}: 缺少 matchHosts / matchUrlKeywords / matchSiteApis / repositoryFingerprints / matchRepositoryUrls 中的至少一项")
        size_bytes = entry.get("sizeBytes")
        if size_bytes is not None and (
            isinstance(size_bytes, bool) or not isinstance(size_bytes, int)
            or size_bytes <= 0 or size_bytes > MAX_ZIP_BYTES
        ):
            report.error(f"{where}: sizeBytes 必须为 1..{MAX_ZIP_BYTES} 的整数（当前 {size_bytes}）")
    aliases = manifest.get("aliases", {})
    if not isinstance(aliases, dict):
        report.error(f"{manifest_path}: aliases 必须为对象")
    else:
        for old_id, target in aliases.items():
            if not isinstance(old_id, str) or not ID_PATTERN.fullmatch(old_id) or old_id.lower() in seen_ids or not isinstance(target, str) or target.lower() not in seen_ids:
                report.error(f"{manifest_path}: aliases 必须从非活动旧 ID 指向唯一活动 ID")
    return [entry for entry in entries if isinstance(entry, dict)]


def cross_check_dirs(entries: list[dict], pack_dirs: dict[str, Path], report: Report) -> None:
    for entry in entries:
        pack_id = str(entry.get("id") or "")
        if pack_id not in pack_dirs:
            report.warn(f"manifest: 包 {pack_id} 在 packs/ 下没有对应目录")
            continue
        pack_json_path = pack_dirs[pack_id] / "pack.json"
        pack_json = load_json(pack_json_path) if pack_json_path.is_file() else {}
        if not pack_json:
            continue
        if str(pack_json.get("version") or "") != str(entry.get("version") or ""):
            report.error(
                f"manifest vs packs/{pack_id}: 版本不一致（清单 {entry.get('version')} / pack.json {pack_json.get('version')}）"
            )
        site_count = entry.get("siteCount")
        if site_count is not None and site_count != len(pack_json.get("sites") or []):
            report.error(
                f"manifest vs packs/{pack_id}: siteCount {site_count} 与规则数 {len(pack_json.get('sites') or [])} 不一致"
            )
    manifest_ids = {str(e.get("id") or "") for e in entries}
    for pack_id in pack_dirs:
        if pack_id not in manifest_ids:
            report.warn(f"packs/{pack_id}: 尚未登记进 manifest.json")


def verify_zip_against_entry(zip_info: dict, entry: dict, source: str, report: Report) -> None:
    expected_sha = str(entry.get("sha256") or "").lower()
    actual_sha = str(zip_info["sha256"]).lower()
    if expected_sha != actual_sha:
        report.error(f"{source}: SHA-256 不一致（清单 {expected_sha} / 实际 {actual_sha}）")
    expected_size = entry.get("sizeBytes")
    if expected_size is not None and (
        isinstance(expected_size, bool) or not isinstance(expected_size, int) or expected_size != zip_info["size"]
    ):
        report.error(f"{source}: sizeBytes 不一致（清单 {expected_size} / 实际 {zip_info['size']}）")
    pack_json = zip_info.get("pack")
    if not isinstance(pack_json, dict):
        report.error(f"{source}: ZIP 内 pack.json 根节点不是对象")
        return
    if str(pack_json.get("id") or "") != str(entry.get("id") or ""):
        report.error(f"{source}: ZIP 内 pack.json id 与清单不一致")
    if str(pack_json.get("version") or "") != str(entry.get("version") or ""):
        report.error(f"{source}: ZIP 内 pack.json version 与清单不一致")
    site_count = entry.get("siteCount")
    sites = pack_json.get("sites") or []
    if site_count is not None and (
        isinstance(site_count, bool) or not isinstance(site_count, int) or not isinstance(sites, list) or site_count != len(sites)
    ):
        report.error(f"{source}: ZIP 内规则数 {len(sites) if isinstance(sites, list) else '(非数组)'} 与清单 siteCount {site_count} 不一致")


def main() -> int:
    parser = argparse.ArgumentParser(description="流光影院资源包结构与 SHA-256 一致性自检")
    parser.add_argument("--repo", type=Path, default=None, help="资源包仓库目录（含 manifest.json、packs/、dist/）")
    parser.add_argument("--assets-dir", type=Path, default=None, help="随包 Assets/RepoPacks 目录（含 manifest.json 与 *.zip）")
    parser.add_argument("--manifest", type=Path, default=None, help="清单路径")
    parser.add_argument("--dist", type=Path, default=None, help="ZIP 产物目录（默认 <repo>/dist 或 --assets-dir）")
    parser.add_argument("--pack", type=Path, default=None, help="只校验指定包目录")
    parser.add_argument("--zip", type=Path, default=None, help="额外校验一个 ZIP 文件")
    parser.add_argument("--verify-sha", action="store_true", help="严格核对清单中每个包的 ZIP SHA-256、体积与规则数")
    args = parser.parse_args()

    report = Report()
    default_assets = Path(__file__).resolve().parent.parent / "src" / "TV" / "Assets" / "RepoPacks"
    base_dir = args.repo or args.assets_dir or default_assets
    manifest_path = args.manifest or (base_dir / "manifest.json")
    dist_dir = args.dist or (args.assets_dir if args.assets_dir else (base_dir / "dist" if (base_dir / "dist").is_dir() else base_dir))

    pack_dirs: dict[str, Path] = {}
    if args.pack:
        pack_dirs[args.pack.name] = args.pack
    elif (base_dir / "packs").is_dir():
        for child in sorted((base_dir / "packs").iterdir()):
            if child.is_dir() and not child.name.startswith("."):
                pack_dirs[child.name] = child

    for name, directory in pack_dirs.items():
        result = check_pack_directory(directory, report)
        if result:
            print(f"[信息] pack {name}: {len(result.get('sites') or [])} 条规则")

    entries: list[dict] = []
    if manifest_path.is_file():
        entries = check_manifest(manifest_path, report)
        if pack_dirs:
            cross_check_dirs(entries, pack_dirs, report)
    else:
        report.error(f"未找到清单 {manifest_path}")

    entries_by_id = {str(e.get("id") or ""): e for e in entries}

    if args.zip:
        zip_info = check_zip(args.zip, report)
        if args.verify_sha and zip_info and zip_info.get("pack"):
            pid = str(zip_info["pack"].get("id") or "")
            if pid in entries_by_id:
                verify_zip_against_entry(zip_info, entries_by_id[pid], str(args.zip), report)
            else:
                report.error(f"{args.zip}: 清单中不存在 id={pid}")
    elif args.verify_sha and entries:
        for entry in entries:
            pack_id = str(entry.get("id") or "")
            version = str(entry.get("version") or "")
            zip_path = dist_dir / f"{pack_id}-v{version}.zip"
            if not zip_path.is_file():
                report.error(f"{zip_path}: 清单登记的 ZIP 文件不存在")
                continue
            zip_info = check_zip(zip_path, report)
            if zip_info:
                verify_zip_against_entry(zip_info, entry, str(zip_path), report)

    return report.finish()


if __name__ == "__main__":
    sys.exit(main())
