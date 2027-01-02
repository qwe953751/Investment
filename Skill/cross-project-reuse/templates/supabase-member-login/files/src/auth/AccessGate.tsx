import { useEffect, useState, type ReactNode } from "react";
import { LoginForm, signOut, useAccount } from "./Account";
import { accessMessage, loadAccess, roleLabels, type Access } from "./access";
import Members from "./Members";

/** 只有已核准的帳號看得到 children。真正的限制在資料庫的 RLS 與函式。 */
export default function AccessGate({ title, children }: { title: string; children: ReactNode }) {
  const { user, resolved } = useAccount();
  const [access, setAccess] = useState<Access | null>(null);
  const [error, setError] = useState("");
  const [showMembers, setShowMembers] = useState(false);

  // 開頁、切換帳號與回到前景時重新確認，核准或停用會即時反映在畫面。
  useEffect(() => {
    setAccess(null);
    setShowMembers(false);
    if (!user) return;
    let live = true;
    const check = () =>
      loadAccess()
        .then((a) => {
          if (live) {
            setAccess(a);
            setError("");
          }
        })
        .catch((e: Error) => live && setError(e.message));
    void check();
    const onVisible = () => document.visibilityState === "visible" && check();
    document.addEventListener("visibilitychange", onVisible);
    return () => {
      live = false;
      document.removeEventListener("visibilitychange", onVisible);
    };
  }, [user]);

  const logout = () => void signOut().catch((e: Error) => setError(e.message));
  if (!resolved) return <p>載入中…</p>;
  if (!user || error || !access || access.status !== "active")
    return (
      <main>
        <h1>{title}</h1>
        {!user ? (
          <LoginForm />
        ) : (
          <>
            <p role="status">{error || (access ? accessMessage(access.status) : "確認帳號權限中…")}</p>
            <button onClick={logout}>登出</button>
          </>
        )}
      </main>
    );
  return (
    <>
      <nav>
        <span>{access.name} · {roleLabels[access.role]}</span>{" "}
        {access.role === "owner" && (
          <button onClick={() => setShowMembers(!showMembers)}>{showMembers ? "返回" : "帳號管理"}</button>
        )}{" "}
        <button onClick={logout}>登出</button>
      </nav>
      {showMembers && access.role === "owner" ? <Members selfId={user.id} /> : children}
    </>
  );
}
