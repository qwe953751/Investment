#!/usr/bin/env bash
#
# 把產生好的靜態網站推上 GitHub Pages 的來源分支（預設 gh-pages）。
#
#   publish-gh-pages.sh [靜態網站目錄]      # 預設 publish/site
#
# 每次都用全新的 orphan commit 覆蓋整個分支，不保留歷史：快照動輒上百 MB，累積下來 clone 會變成災難。
# 要看舊版就用舊 commit 重新產生，原始資料才是真正的來源。
#
# 環境變數（都可選）：
#   GH_PAGES_REMOTE            推到哪裡；預設 origin。CI 裡換成帶 token 的網址或 deploy key 的 SSH 網址。
#   GH_PAGES_BRANCH            分支名稱；預設 gh-pages。
#   GH_PAGES_CNAME             自訂網域。orphan 快照會洗掉 CNAME 檔，有自訂網域就一定要設，否則網域設定會消失。
#   GH_PAGES_SIZE_LIMIT_BYTES  容量上限，達到就中止、什麼都不推；預設 900000000。
#   GH_PAGES_SIZE_WARN_BYTES   容量警告線；預設 700000000。
#   GH_PAGES_FORBID_REGEX      相對路徑符合這個 ERE 就中止（例如 '^data/.*\.json$' 擋住應該壓縮卻沒壓縮的檔案）。
#
# commit 身分固定 github-actions[bot]，不吃本機 git config：這個 commit 躺在公開 repo 的歷史裡，
# 若用本人已驗證的 email，GitHub 會把它連到真實帳號的個人頁面。
#
# 寫法相容 macOS 內建 bash 3.2：變數一律加大括號（3.2 在 UTF-8 下會把緊接的全形字元當成變數名的一部分，
# 配上 set -u 會在推送完成後才以 unbound variable 失敗）。
# 來源：Invest 專案 scripts/publish-gh-pages.sh（2026-10），2026-12-06 去掉專案專屬分類後改成通用版。

set -euo pipefail

site=${1:-publish/site}
branch=${GH_PAGES_BRANCH:-gh-pages}
size_limit=${GH_PAGES_SIZE_LIMIT_BYTES:-900000000}
size_warn=${GH_PAGES_SIZE_WARN_BYTES:-700000000}
forbid=${GH_PAGES_FORBID_REGEX:-}

if [ ! -f "${site}/index.html" ]; then
    echo "找不到 ${site}/index.html，請先產生網站。" >&2
    exit 1
fi

remote=${GH_PAGES_REMOTE:-}
if [ -z "${remote}" ]; then
    remote=$(git remote get-url origin 2>/dev/null) || {
        echo "沒有設定 GH_PAGES_REMOTE，目前目錄也不是有 origin 的 git repo。" >&2
        exit 1
    }
fi

# 有 manifest.json 就把版本印出來：發布的是「上一次產生留下的檔案」，產生到別的目錄時會安靜地推出舊快照，
# 把版本擺在眼前，推錯才看得出來。
version=$(python3 -I -c '
import json, sys
try:
    manifest = json.load(open(sys.argv[1], encoding="utf-8"))
    print(manifest.get("version", "?"))
except FileNotFoundError:
    print("（沒有 manifest.json）")
' "${site}/manifest.json")

work=$(mktemp -d)
trap 'rm -rf "${work}"' EXIT

cp -R "${site}/." "${work}/"
rm -rf "${work}/.git"

# 不讓 Pages 用 Jekyll 處理，否則底線開頭的檔名與資料夾會被吃掉。
touch "${work}/.nojekyll"

if [ -n "${GH_PAGES_CNAME:-}" ]; then
    printf '%s\n' "${GH_PAGES_CNAME}" > "${work}/CNAME"
fi

# 容量守門：量「真正要推出去的內容」。GitHub Pages 網站上限是 1 GB（官方沒說是 10^9 還是 2^30，保守照 10^9），
# actions/deploy-pages 只檢查壓縮後的 artifact，所以網站超過上限之前不會有任何警告。
python3 -I - "${work}" "${size_limit}" "${size_warn}" "${forbid}" <<'PY'
import os
import re
import sys

root, limit, warn, forbid = sys.argv[1], int(sys.argv[2]), int(sys.argv[3]), sys.argv[4]
pattern = re.compile(forbid) if forbid else None
groups = {}
forbidden = []

for directory, subdirectories, names in os.walk(root):
    subdirectories[:] = [name for name in subdirectories if name != '.git']
    for name in names:
        path = os.path.join(directory, name)
        relative = os.path.relpath(path, root).replace(os.sep, '/')
        size = os.lstat(path).st_size
        parts = relative.split('/')
        group = '/'.join(parts[:2]) + '/' if len(parts) > 2 else (parts[0] + '/' if len(parts) == 2 else './')
        files, total = groups.get(group, (0, 0))
        groups[group] = (files + 1, total + size)
        if pattern and pattern.search(relative):
            forbidden.append(relative)

total = sum(size for _, size in groups.values())
count = sum(files for files, _ in groups.values())
print(f'容量守門：準備推送 {count} 個檔案，合計 {total / 1e6:.1f} MB（警告 {warn / 1e6:.0f} MB、上限 {limit / 1e6:.0f} MB）')
for group, (files, size) in sorted(groups.items(), key=lambda item: -item[1][1])[:12]:
    print(f'  {group:<32} {size / 1e6:8.1f} MB  {files:6d} 檔')
# stdout 在管線裡是整塊緩衝、stderr 不是；先 flush，CI 的 log 才不會錯誤訊息跑到表格前面。
sys.stdout.flush()

if forbidden:
    print(f'::error::有 {len(forbidden)} 個檔案符合禁止規則（例如 {forbidden[0]}）；輸出目錄可能沒清乾淨，請用全新的空目錄重新產生。', file=sys.stderr)
    sys.exit(1)
if total >= limit:
    print(f'::error::網站 {total / 1e6:.1f} MB 已達上限 {limit / 1e6:.0f} MB，不推送。先看上面各類別大小再瘦身，不要直接調高上限。', file=sys.stderr)
    sys.exit(1)
if total >= warn:
    print(f'::warning::網站 {total / 1e6:.1f} MB 已超過警告線 {warn / 1e6:.0f} MB；再加資料類型前先量容量。')
PY

cd "${work}"
git init -q -b "${branch}"
git config user.name 'github-actions[bot]'
git config user.email '41898282+github-actions[bot]@users.noreply.github.com'
git add -A
git commit -qm "更新網站快照 ${version}"
git push -qf "${remote}" "${branch}"

echo "已發布快照 ${version} 到 ${branch}"
