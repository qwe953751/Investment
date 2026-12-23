#!/usr/bin/env bash
# 由盤中接力鏈準時叫起「整天都要跑」的流程：加密貨幣半小時快照、月營收。
#
# 這兩條原本只靠 GitHub schedule，2026-12 實測加密一天只跑 3～5 次（應為 48 次）、
# 月營收公告期一天 1～2 次（應為 7 次）。它們自己的 cron 留著當備援，重複由 market-run-gate.mjs 擋下。
#
# 用法：relay-side-dispatch.sh once   檢查一次（等待開盤的迴圈每 5 分鐘呼叫）
#       relay-side-dispatch.sh loop   每 5 分鐘檢查一次，直到所在的 job 結束（收集盤中報價時在背景跑）
#
# 任何失敗都只留警告、以 0 結束：派工是順便做的事，不能拖垮收集。
set -uo pipefail

CRYPTO_INTERVAL_SECONDS=1680   # 28 分鐘；每 5 分鐘醒一次，實際間隔約 30 分鐘。
STATE_DIR=${RUNNER_TEMP:-/tmp}

# 參數：workflow 檔名、從哪個時刻（epoch）起的 run 算數、名稱。
kick() {
    local file=$1 since=$2 label=$3 now last decision
    now=$(date +%s)

    # 剛派工的 run 不一定馬上查得到；20 分鐘內不重複問。
    last=$(cat "$STATE_DIR/kicked-$file" 2>/dev/null || echo 0)
    [ $(( now - last )) -ge 1200 ] || return 0

    if ! decision=$(node scripts/market-run-gate.mjs --repository "$GITHUB_REPOSITORY" --workflow "$file" \
            --business-date "$(date -d "@$since" +%F)" --since "$(date -d "@$since" +%H:%M)") || [ -z "$decision" ]; then
        echo "::warning::查不到${label}的執行狀態，下一次再檢查。"
        return 0
    fi
    [ "$(echo "$decision" | jq -r '.dispatch')" = 'true' ] || return 0

    if gh api --method POST "repos/$GITHUB_REPOSITORY/actions/workflows/$file/dispatches" -f ref=main; then
        echo "$now" > "$STATE_DIR/kicked-$file"
        echo "台北 $(date '+%F %T')：派工${label}。"
    else
        echo "::warning::派工${label}失敗，下一次再試。"
    fi
    return 0
}

# 月營收今天最近一個該跑的時刻；還沒到第一個就回空字串。時刻與 revenue.yml 的 cron 相同。
revenue_slot() {
    local hhmm day slot latest=''
    hhmm=$(date +%H%M); day=$(date +%d)
    local slots='1920'
    [ "$((10#$day))" -le 10 ] && slots='0920 1120 1320 1520 1720 1920 2120'
    for slot in $slots; do
        [ "$((10#$hhmm))" -ge "$((10#$slot))" ] && latest=$slot
    done
    echo "$latest"
}

check() {
    local slot
    kick crypto-market-snapshot.yml $(( $(date +%s) - CRYPTO_INTERVAL_SECONDS )) '加密貨幣半小時快照'
    slot=$(revenue_slot)
    if [ -n "$slot" ]; then
        kick revenue.yml "$(date -d "$(date +%F) ${slot:0:2}:${slot:2:2}:00" +%s)" '月營收'
    fi
    return 0
}

case "${1:-once}" in
    once) check ;;
    loop) while :; do check; sleep 300; done ;;
    *) echo "用法：$0 once|loop" >&2; exit 2 ;;
esac
exit 0
