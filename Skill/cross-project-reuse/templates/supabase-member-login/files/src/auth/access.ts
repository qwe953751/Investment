import { cloud } from "./cloud";

export type Role = "owner" | "member";
export type Status = "pending" | "active" | "disabled";
export type Access = { name: string; role: Role; status: Status };
export type Member = {
  user_id: string;
  email: string;
  display_name: string;
  role: Role;
  status: Status;
  created_at: string;
};
export const roleLabels: Record<Role, string> = {
  owner: "管理者",
  member: "一般使用者",
};
export const statusLabels: Record<Status, string> = {
  pending: "待核准",
  active: "使用中",
  disabled: "已停用",
};

export function accessMessage(status: Status) {
  return status === "disabled"
    ? "這個帳號已停用，請聯絡管理者。"
    : "帳號已建立，等待管理者核准後即可使用。";
}

export function cloudMessage(message: string) {
  if (/invalid login credentials/i.test(message)) return "帳號或密碼不正確。";
  if (/email not confirmed/i.test(message))
    return "請先到信箱點確認連結，再登入。";
  if (/user already registered/i.test(message)) return "這個 email 已註冊，請直接登入。";
  return /failed to fetch|fetch failed|networkerror|load failed/i.test(message)
    ? "連不到雲端服務。請確認網路，或稍後再試。"
    : message;
}

// 畫面依這裡的結果顯示或隱藏；真正的限制在資料庫的 RLS 與函式。
// 帳號第一次登入時，後端會建立一筆待核准的申請。
export async function loadAccess(): Promise<Access> {
  const { data, error } = await cloud.rpc("__PREFIX__my_access").maybeSingle<{
    display_name: string;
    role: Role;
    status: Status;
  }>();
  if (error)
    throw new Error(`讀取帳號權限失敗：${cloudMessage(error.message)}`);
  return data
    ? { name: data.display_name, role: data.role, status: data.status }
    : { name: "", role: "member", status: "pending" };
}
export async function listMembers(): Promise<Member[]> {
  const { data, error } = await cloud.rpc("__PREFIX__list_members");
  if (error)
    throw new Error(
      error.code === "42501"
        ? "只有管理者可以管理帳號。"
        : `讀取使用者失敗：${cloudMessage(error.message)}`,
    );
  return data as Member[];
}
export async function updateMember(
  member: Pick<Member, "user_id">,
  role: Role,
  status: Status,
) {
  const { error } = await cloud.rpc("__PREFIX__update_member", {
    target: member.user_id,
    new_role: role,
    new_status: status,
  });
  if (!error) return;
  throw new Error(
    error.code === "42501"
      ? "只有管理者可以管理帳號。"
      : error.code === "PT403"
        ? "不能變更自己的權限。"
        : `更新失敗：${cloudMessage(error.message)}`,
  );
}
