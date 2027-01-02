import { beforeEach, expect, it, vi } from "vitest";
import { renderToStaticMarkup } from "react-dom/server";
const mock = vi.hoisted(() => ({ rpc: vi.fn(), maybeSingle: vi.fn() }));
vi.mock("../src/auth/cloud", () => ({
  cloud: {
    rpc: mock.rpc,
  },
}));
import {
  accessMessage,
  cloudMessage,
  listMembers,
  loadAccess,
  updateMember,
  type Member,
} from "../src/auth/access";
import { MemberRow } from "../src/auth/Members";

const id = "11111111-1111-4111-8111-111111111111";
const member = (overrides: Partial<Member> = {}): Member => ({
  user_id: id,
  email: "synthetic@example.invalid",
  display_name: "合成使用者",
  role: "member",
  status: "active",
  created_at: "2026-12-15T00:00:00Z",
  ...overrides,
});
beforeEach(() => vi.clearAllMocks());

it("沒有權限資料時當成待核准，不給予任何權限", async () => {
  mock.rpc.mockReturnValue({ maybeSingle: mock.maybeSingle });
  mock.maybeSingle.mockResolvedValue({ data: null, error: null });
  expect(await loadAccess()).toEqual({
    name: "",
    role: "member",
    status: "pending",
  });
  expect(mock.rpc).toHaveBeenCalledWith("__PREFIX__my_access");
});
it("讀取權限失敗時回報錯誤，不當成有權限", async () => {
  mock.rpc.mockReturnValue({ maybeSingle: mock.maybeSingle });
  mock.maybeSingle.mockResolvedValue({
    data: null,
    error: { message: "TypeError: Failed to fetch" },
  });
  await expect(loadAccess()).rejects.toThrow("連不到雲端服務");
});
it("待核准與已停用的說明不同", () => {
  expect(accessMessage("pending")).toContain("核准");
  expect(accessMessage("disabled")).toContain("已停用");
  expect(cloudMessage("Invalid login credentials")).toContain("不正確");
  expect(cloudMessage("Email not confirmed")).toContain("確認");
  expect(cloudMessage("其他錯誤")).toBe("其他錯誤");
});
it("後端拒絕時顯示可理解的原因", async () => {
  mock.rpc.mockResolvedValue({ data: null, error: { code: "42501" } });
  await expect(listMembers()).rejects.toThrow("只有管理者");
  mock.rpc.mockResolvedValue({ data: null, error: { code: "PT403" } });
  await expect(updateMember(member(), "member", "active")).rejects.toThrow(
    "不能變更自己",
  );
  expect(mock.rpc).toHaveBeenLastCalledWith("__PREFIX__update_member", {
    target: id,
    new_role: "member",
    new_status: "active",
  });
});
it("依狀態提供操作，自己的帳號沒有操作", () => {
  const render = (m: Member, self = false) =>
    renderToStaticMarkup(
      <MemberRow member={m} self={self} busy={false} onChange={() => {}} />,
    );
  const active = render(member());
  expect(active).toContain("設為管理者");
  expect(active).toContain("停用");
  expect(active).toContain("2026年12月15日");
  expect(render(member({ status: "pending" }))).toContain("核准");
  expect(render(member({ status: "pending" }))).toContain("拒絕");
  expect(render(member({ status: "disabled" }))).toContain("恢復使用");
  expect(render(member({ role: "owner" }), true)).not.toContain("<button");
});
