"""Rebuild official packs from verified archives plus isolated -RoutesOnly probes.

Only existing public identities are matched. The published text uses controlled
labels, never a site URL, ext, headers, local path or error text from the probe.
"""
import argparse
import hashlib
import json
from pathlib import Path
import re
import runpy
from urllib.parse import urlsplit
from zipfile import ZipFile

builder = runpy.run_path(str(Path(__file__).with_name("build-repo-packs.py")))
NOTICES = {
    "arm-so-protected": ("restricted", "依赖安卓 ARM 原生组件，暂缺可用的桌面规则。"),
    "remote-dex-loader": ("restricted", "依赖远程加载的安卓组件，暂缺可用的桌面规则。"),
    "encrypted-native-ext": ("restricted", "FishGuard 扩展配置已加密，暂缺可用的桌面目录。"),
    "amns-hema-session": ("pending", "该站点的目录会话尚待适配。"),
    "amns-tsty-signature": ("pending", "该站点的目录签名尚待适配。"),
    "external-code-disabled": ("external", "外部目录适配器默认关闭。仅对可信仓库启用。"),
}
ROUTES = {
    "Tool": ("tool", "工具入口，按功能打开对应页面。"),
    "RepoPackVodProvider": ("rule", "匹配适配包规则，实际可用性取决于上游接口。"),
    "Java CatVod": ("external", "通过目录桥读取，播放需要客户端支持。"),
    "JsSpiderClient": ("external", "通过脚本目录读取，播放需要客户端支持。"),
    "PySpiderClient": ("external", "通过脚本目录读取，播放需要客户端支持。"),
    "SeedhubVodProvider": ("native", "如遇站点验证，请在客户端完成验证后重试。"),
}


def load(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def write(path, data, newline="\r\n"):
    path.parent.mkdir(exist_ok=True, parents=True)
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", "utf-8", newline=newline)


def classify(row):
    notice = row.get("NoticeReason")
    if type(row.get("SearchEligible")) is not bool or type(row.get("PickerSupported")) is not bool:
        raise ValueError("缺少路由能力标志")
    if notice:
        if row["SearchEligible"] or row["PickerSupported"]:
            raise ValueError("受限条目仍参与搜索或浏览")
        return NOTICES[notice]
    impl = row["Implementation"]
    if impl in ROUTES:
        return ROUTES[impl]
    if impl == "CMS" or re.fullmatch("[A-Za-z0-9]+Provider", impl):
        return "native", "使用客户端内置目录。可用线路以站点实际返回为准。"
    raise ValueError("新路由类型需要人工确认")


def keyed(items):
    items = list(items)
    mapped = dict(items)
    if len(items) != len(mapped):
        raise ValueError("存在重复身份")
    return mapped


def sync(args):
    if not re.fullmatch(r"\d+\.\d+\.\d+", args.version):
        raise ValueError("无效版本")
    if not re.fullmatch(r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z", args.updated_at):
        raise ValueError("请填写 UTC 时间")
    out = args.output_root
    # Never mix leftover files or overwrite sources on a partial run.
    out.mkdir(parents=True, exist_ok=False)
    dist = out / "dist"
    dist.mkdir()
    manifest = load(args.repo / "manifest.json")
    if manifest != load(args.assets / "manifest.json"):
        raise ValueError("客户端与公开索引基线不一致")
    coverage = load(args.repo / "docs/reference-site-coverage.json")
    public = keyed(((item["pack"], item["key"]), item) for item in coverage)
    version = args.version
    for entry in manifest["packs"]:
        pack_id = entry["id"]
        if not re.fullmatch(r"[a-z0-9-]+", pack_id):
            raise ValueError("不安全的包名称")
        old_version = entry["version"]
        if not re.fullmatch(r"\d+\.\d+\.\d+", old_version) or tuple(map(int, version.split("."))) <= tuple(map(int, old_version.split("."))):
            raise ValueError("目标版本必须高于原版本")
        archive = args.assets / f"{pack_id}-v{old_version}.zip"
        if archive.stat().st_size != entry["sizeBytes"] or hashlib.sha256(archive.read_bytes()).hexdigest() != entry["sha256"]:
            raise ValueError("基线归档校验失败")
        directory = out / "packs" / pack_id
        with ZipFile(archive) as z:
            builder["validate_archive_paths"](z)
            budget = builder["ArchiveReadBudget"]()
            for info in z.infolist():
                rel = builder["safe_relative_name"](info.filename)
                if rel.suffix not in builder["ALLOWED_SUFFIXES"]:
                    raise ValueError("不支持的包资源类型")
                dest = directory / rel
                dest.parent.mkdir(parents=True, exist_ok=True)
                dest.write_bytes(budget.read(z, info.filename))
        pack = load(directory / "pack.json")
        if pack["id"] != pack_id or pack["version"] != old_version or pack != load(args.repo / "packs" / pack_id / "pack.json"):
            raise ValueError("基线规则与源码不一致")
        probe = args.routes / pack_id.removesuffix("-desktop") / "probe.jsonl"
        rows = keyed((r["Key"], r) for r in map(json.loads, probe.read_text("utf-8-sig").splitlines()))
        if set(rows) != {s["key"] for s in pack["sites"]} or len(rows) != entry["siteCount"]:
            raise ValueError("站点集合已变化，需重新核对仓库身份和规则")
        for rule in pack["sites"]:
            key = rule["key"]
            row = rows[key]
            if row["RepositoryFingerprint"] not in entry["repositoryFingerprints"]:
                raise ValueError("路由报告来自其他仓库")
            status, reason = classify(row)
            if rule["kind"] == "info":
                rule["message"] = reason
            public.pop((pack_id, key)).update(status=status, reason=reason, searchByDefault=row["SearchEligible"])
        entry["version"] = pack["version"] = version
        desc = "按仓库身份匹配规则，优先使用客户端可用接口。受限条目保留原因，不参与检索。"
        readme = directory / "README.md"
        content = readme.read_text("utf-8").replace(pack["description"], desc)
        readme.write_text(content, "utf-8", newline="\r\n")
        entry["description"] = pack["description"] = desc
        write(directory / "pack.json", pack)
        bundle = builder["build_zip"](directory, dist, version)
        url = entry["downloadUrl"]
        if urlsplit(url).hostname != "github.com" or not url.endswith("/reference-repositories-v" + old_version + "/" + archive.name):
            raise ValueError("未知的发布地址")
        entry["downloadUrl"] = url.rsplit("/", 2)[0] + f"/reference-repositories-v{version}/{bundle.name}"
        entry["sizeBytes"] = bundle.stat().st_size
        entry["sha256"] = hashlib.sha256(bundle.read_bytes()).hexdigest()
        print(f"{pack_id} {len(rows)}")
    if public:
        raise ValueError("公开覆盖表存在未匹配的条目")
    manifest["updatedAt"] = args.updated_at
    write(out / "manifest.json", manifest)
    write(out / "docs/reference-site-coverage.json", coverage, "\n")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description="使用七仓路由复核结果更新适配包说明与索引，不改写可执行规则")
    for name in ("repo", "routes", "output-root"):
        parser.add_argument("--" + name, type=Path, required=True)
    parser.add_argument("--assets", type=Path, default=Path("src/TV/Assets/RepoPacks"))
    parser.add_argument("--version", required=True)
    parser.add_argument("--updated-at", required=True)
    sync(parser.parse_args())
