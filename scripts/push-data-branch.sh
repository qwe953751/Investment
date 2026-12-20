#!/usr/bin/env bash
# 把目前 HEAD 推上 data 分支；被別的流程搶先時，接到對方後面再推。
#
# 用法（在 data 的 checkout 裡執行，呼叫端先完成 commit）：
#     bash ../scripts/push-data-branch.sh
#
# 台股、美股、日韓、加密貨幣、配息流程都會推 data，時間一重疊就會有人被拒絕
# （2026-12 的「保存狀態」被拒 3 次，整輪標紅、鈴鐺誤報排行過期）。
#
# 絕不強制推送。兩邊改到同一個檔案時停下並回報，不自動選邊：行情只增不減。
set -uo pipefail

max_attempts="${PUSH_DATA_MAX_ATTEMPTS:-5}"
retry_seconds="${PUSH_DATA_RETRY_SECONDS:-3}"

for (( attempt = 1; attempt <= max_attempts; attempt++ )); do
    if git push -q origin HEAD:data; then
        echo "已推上 data 分支（第 $attempt 次）。"
        exit 0
    fi

    [ "$attempt" -eq "$max_attempts" ] && break

    echo "推送 data 未成功，接上遠端最新內容後重試（第 $attempt 次）。" >&2
    sleep $(( retry_seconds * attempt ))

    # 取不到遠端多半是暫時的網路問題，留給下一次嘗試。
    git fetch -q origin data || continue

    if ! git rebase -q --autostash FETCH_HEAD; then
        git rebase --abort 2>/dev/null
        echo "::error::data 分支有其他流程改了同一個檔案，無法自動合併。沒有推送，也沒有覆蓋任何資料。" >&2
        exit 1
    fi
done

echo "::error::data 分支連續 $max_attempts 次推送失敗。" >&2
exit 1
