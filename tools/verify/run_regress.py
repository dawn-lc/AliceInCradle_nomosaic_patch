#!/usr/bin/env python3
"""发布前本地回归：BepInEx 自动安装 / 自动更新链路。

用法：
    dotnet build AIC_Nomosaic.sln -c Release
    python tools/verify/run_regress.py [-v]

退出码 0 = 全绿（允许 SKIP）；1 = 存在 FAIL。

可选环境变量：
    AIC_OLD_BEPINEX_CORE  某个旧版 BepInEx 的 core 目录（用于「旧版升级」用例，缺失则该用例 SKIP）
    AIC_GAME_ROOT         真实游戏目录（只做只读校验 + 不写盘检查，缺失则 SKIP）
"""

import json
import os
import msvcrt
import re
import shutil
import subprocess
import sys
import tempfile
import time

VERBOSE = "-v" in sys.argv
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
TOOL = os.path.join(ROOT, "src", "AIC_nomosaic_tool", "bin", "Release", "net48", "AIC_nomosaic_tool.exe")
PROBE = os.path.join(ROOT, "tools", "verify", "BepInExProbe", "bin", "Release", "net48", "AIC.BepInExProbe.exe")
UIPROBE = os.path.join(ROOT, "tools", "verify", "UiProbe", "bin", "Release", "net48", "AIC.UiProbe.exe")
CACHE = os.path.join(os.environ.get("LOCALAPPDATA", tempfile.gettempdir()), "AIC_NoMosaic", "cache")
WORK = tempfile.mkdtemp(prefix="aic_regress_")

results = []


def dec(raw):
    """控制台输出按 GBK/UTF-8 里更干净的那个解码（Windows 中文环境默认 GBK）。"""
    best = ""
    best_bad = None
    for enc in ("gbk", "utf-8"):
        text = raw.decode(enc, "replace")
        bad = text.count("\ufffd")
        if best_bad is None or bad < best_bad:
            best, best_bad = text, bad
    return best


def run(*args, timeout=300):
    p = subprocess.run([PROBE, TOOL] + list(args), capture_output=True, timeout=timeout)
    out = dec(p.stdout) + dec(p.stderr)
    if VERBOSE:
        print(out)
    return p.returncode, out


def ui(root, auto, png="", switch_to="", timeout=180):
    args = [UIPROBE, TOOL, root, "1" if auto else "0", png]
    if switch_to:
        args.append(switch_to)
    p = subprocess.run(args, capture_output=True, timeout=timeout)
    out = dec(p.stdout) + dec(p.stderr)
    if VERBOSE:
        print(out)
    return out


def field(out, name):
    """取 `名字 = 值` / `名字=值` 形式的一行（容忍缩进）。"""
    m = re.search(r"^[ \t]*" + re.escape(name) + r"[ \t]*=[ \t]*(.*)$", out, re.M)
    return m.group(1).strip() if m else None


def check(name, ok, detail=""):
    """ok=None 表示 SKIP（前置条件不满足）。"""
    if ok is None:
        results.append((name, None, detail))
        print("SKIP  " + name + ("   " + detail if detail else ""))
        return
    ok = bool(ok)
    results.append((name, ok, detail))
    print(("PASS  " if ok else "FAIL  ") + name + ("   " + detail if detail and not ok else ""))


def mkroot(path):
    if os.path.isdir(path):
        shutil.rmtree(path, ignore_errors=True)
    managed = os.path.join(path, "AliceInCradle_Data", "Managed")
    os.makedirs(managed, exist_ok=True)
    with open(os.path.join(managed, "Assembly-CSharp.dll"), "wb") as f:
        f.write(b"F")
    return path


def cache_zip():
    if not os.path.isdir(CACHE):
        return None
    zips = sorted(f for f in os.listdir(CACHE) if f.endswith(".zip"))
    return os.path.join(CACHE, zips[0]) if zips else None


def main():
    print("仓库：" + ROOT)
    missing = [p for p in (TOOL, PROBE, UIPROBE) if not os.path.isfile(p)]
    if missing:
        print("缺少构建产物，先执行 dotnet build AIC_Nomosaic.sln -c Release：")
        for p in missing:
            print("  " + p)
        return 1

    # ---- 元数据通道 ----
    rc, out = run("latest")
    latest = field(out, "Version")
    digest_ok = bool(re.search(r"AssetSha256 = [0-9a-f]{12}", out))
    api_limited = "API" in out and ("限流" in out or "受限" in out)
    if not latest:
        check("channel_api", False, out.strip()[-160:])
    elif digest_ok:
        check("channel_api", True)
    else:
        # GitHub 未认证限额 60 次/小时，跑多了会 403；此时只能验证兜底通道
        check("channel_api", None, "GitHub API 限流，未取到官方 digest（可设 GITHUB_TOKEN 后重跑）")

    if not latest:
        print("无法取得最新版本（可能断网/限流），其余用例无从判断。")
        return 1

    meta_path = os.path.join(CACHE, "latest-release.json")
    meta = json.load(open(meta_path, encoding="utf-8")) if os.path.isfile(meta_path) else {}
    check("meta_digest", bool(meta.get("sha256")) if digest_ok else None,
          "cache json 里应带官方摘要" if digest_ok else "API 限流，无摘要可写")

    rc, out = run("probe")
    check("channel_probe", ("Version = " + latest) in out)

    rc, out = run("ver")
    ver_ok = all(s in out for s in (
        "[v1.2.3] vs [1.2.3.0] => 0",
        "[1.2.3] vs [1.2.4] => -1",
        "[1.2.10] vs [1.2.9] => 1",
        "[1.2.3+abc123] vs [1.2.3] => 0",
    ))
    check("ver_table", ver_ok)

    # ---- 安装路径 ----
    fresh = mkroot(os.path.join(WORK, "fresh"))
    rc, out = run("web", fresh)
    check("install_fresh", ("Version = " + latest) in out, out.strip()[-120:])
    check("install_fresh_winhttp", os.path.isfile(os.path.join(fresh, "winhttp.dll")))
    check("install_fresh_core", os.path.isfile(os.path.join(fresh, "BepInEx", "core", "BepInEx.dll")))

    zip_path = cache_zip()
    check("package_cached", bool(zip_path))

    zipped = mkroot(os.path.join(WORK, "zip"))
    if zip_path:
        rc, out = run("zip", zipped, zip_path)
        check("install_zip", ("Version = " + latest) in out)
    else:
        check("install_zip", None, "缓存里没有 zip")

    rc, out = run("hascache")
    check("offline_hascache", "HasCachedPackage=True" in out)
    cached_root = mkroot(os.path.join(WORK, "cached"))
    rc, out = run("cached", cached_root)
    check("offline_install", ("Version = " + latest) in out)

    # 版本绑定：目标版本故意给一个不可能的值
    if zip_path:
        rc, out = run("installzip", fresh, zip_path, "0.0.1")
        check("binding_reject", "EXCEPTION" in out and "InvalidOperationException" in out)

    bad_zip = os.path.join(WORK, "bad.zip")
    with open(bad_zip, "wb") as f:
        f.write(b"not a zip")
    rc, out = run("zip", fresh, bad_zip)
    check("corrupt_reject", "EXCEPTION" in out and "InvalidOperationException" in out)

    rc, out = run("sidecar")
    check("sidecar_guard", "RESULT sidecar_guard=OK" in out, out.strip()[-160:])
    run("web", fresh)   # 该用例会删掉缓存 zip，这里重新下载以恢复缓存与旁注

    # 旁注缺失时必须拒绝复用缓存
    if zip_path:
        side = zip_path + ".sha256"
        keep = side + ".regress"
        had = os.path.isfile(side)
        if had:
            shutil.move(side, keep)
        rc, out = run("verifycache", zip_path, latest, str(meta.get("size", 0)))
        check("cache_no_digest_reject", "VerifyCached(no digest)=False" in out)
        if had:
            shutil.move(keep, side)
        rc, out = run("verifycache", zip_path, latest, str(meta.get("size", 0)))
        check("cache_sidecar_accept", "VerifyCached(no digest)=True" in out)

    # ---- 旧版升级（需要 AIC_OLD_BEPINEX_CORE）----
    old_core = os.environ.get("AIC_OLD_BEPINEX_CORE", "")
    if old_core and os.path.isdir(old_core):
        old_root = mkroot(os.path.join(WORK, "old"))
        dst = os.path.join(old_root, "BepInEx", "core")
        os.makedirs(dst, exist_ok=True)
        for name in os.listdir(old_core):
            src = os.path.join(old_core, name)
            if os.path.isfile(src):
                shutil.copy(src, os.path.join(dst, name))
        os.makedirs(os.path.join(old_root, "BepInEx", "config"), exist_ok=True)
        with open(os.path.join(old_root, "BepInEx", "config", "keep.txt"), "wb") as f:
            f.write(b"KEEP")
        rc, out = run("installed", old_root)
        prev = field(out, "installed") or ""
        rc, out = run("web", old_root)
        check("upgrade_old", bool(prev) and ("PreviousVersion = " + prev) in out and "Updated = True" in out,
              out.strip()[-160:])
        keep_file = os.path.join(old_root, "BepInEx", "config", "keep.txt")
        check("upgrade_config_kept", os.path.isfile(keep_file) and open(keep_file, "rb").read() == b"KEEP")
    else:
        check("upgrade_old", None, "未设置 AIC_OLD_BEPINEX_CORE")
        check("upgrade_config_kept", None, "同上")

    # ---- 游戏占用 ----
    dll = os.path.join(fresh, "AliceInCradle_Data", "Managed", "Assembly-CSharp.dll")
    handle = open(dll, "r+b")
    msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 5)
    rc, out = run("running", fresh)
    check("running_detect", "IsGameRunning=True" in out)
    rc, out = run("web", fresh)
    check("running_refuse", "EXCEPTION" in out)
    handle.close()
    rc, out = run("running", fresh)
    check("running_release", "IsGameRunning=False" in out)

    # ---- 元数据缓存健壮性 ----
    rc, out = run("dirty")
    check("dirty_cache_heal", "RESULT dirty_no_nullcache=OK" in out, out.strip()[-160:])
    check("dirty_cache_digest", "RESULT dirty_digest=OK" in out if digest_ok else None,
          "" if digest_ok else "API 限流，只验证了脏缓存被清除")
    rc, out = run("fallback")
    check("fallback_no_persist", "RESULT fallback_nocache=OK" in out)
    check("fallback_memory_reuse", "RESULT fallback_reuse=OK" in out)
    run("latest")   # 兜底用例会删掉缓存，这里补回带摘要的元数据

    # ---- UI 触发点 ----
    ui_fresh = mkroot(os.path.join(WORK, "ui_fresh"))
    out = ui(ui_fresh, True)
    btn = field(out, "btn")
    check("ui_fresh_no_write", not os.path.isdir(os.path.join(ui_fresh, "BepInEx")))
    check("ui_fresh_button", btn is not None and "安装 BepInEx" in btn, str(btn))

    out = ui(fresh, True)
    status = field(out, "status") or ""
    check("ui_latest", "已是最新" in status, status)

    out = ui(fresh, False)
    btn = field(out, "btn") or ""
    status = field(out, "status") or ""
    check("ui_autoff", status == "" and "点击检查更新" in btn, btn + " | " + status)

    other = mkroot(os.path.join(WORK, "switch_from"))
    out = ui(other, True, "", fresh)
    status = field(out, "status") or ""
    check("ui_switch", "已是最新" in status, status)

    # ---- 真机只读校验（可选）----
    game = os.environ.get("AIC_GAME_ROOT", "")
    if game and os.path.isdir(game):
        def snapshot():
            snap = {}
            for rel in ("winhttp.dll", "doorstop_config.ini",
                        os.path.join("BepInEx", "core", "BepInEx.dll")):
                p = os.path.join(game, rel)
                snap[rel] = (os.path.isfile(p), os.path.getmtime(p) if os.path.isfile(p) else 0)
            return snap
        before = snapshot()
        rc, out = run("installed", game)
        got = field(out, "installed")
        out2 = ui(game, True)
        after = snapshot()
        check("real_game_readonly", before == after, "真实游戏目录被改动了")
        check("real_game_version", bool(got), str(got))
    else:
        check("real_game_readonly", None, "未设置 AIC_GAME_ROOT")
        check("real_game_version", None, "同上")

    bad = [r for r in results if r[1] is False]
    skipped = [r for r in results if r[1] is None]
    print("")
    print("==== PASS=%d FAIL=%d SKIP=%d ====" % (len(results) - len(bad) - len(skipped), len(bad), len(skipped)))
    if bad:
        print("失败项：" + ", ".join(b[0] for b in bad))
    if skipped:
        print("跳过项：" + ", ".join(s[0] for s in skipped))
    return 1 if bad else 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    finally:
        shutil.rmtree(WORK, ignore_errors=True)