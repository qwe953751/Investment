import { useEffect, useState } from "react";
import type { User } from "@supabase/supabase-js";
import { cloudMessage } from "./access";
import { cloud } from "./cloud";

export function useAccount() {
  const [user, setUser] = useState<User | null>(null);
  const [resolved, setResolved] = useState(false);
  useEffect(() => {
    let live = true;
    cloud.auth
      .getSession()
      .then(({ data }) => {
        if (live) {
          setUser(data.session?.user || null);
          setResolved(true);
        }
      })
      .catch(() => {
        if (live) {
          setUser(null);
          setResolved(true);
        }
      });
    const {
      data: { subscription },
    } = cloud.auth.onAuthStateChange((_event, session) => {
      if (live) {
        setUser(session?.user || null);
        setResolved(true);
      }
    });
    return () => {
      live = false;
      subscription.unsubscribe();
    };
  }, []);
  return { user, resolved };
}

export function LoginForm() {
  const [mode, setMode] = useState<"signIn" | "signUp">("signIn");
  const [email, setEmail] = useState("");
  const [password, setPassword] = useState("");
  const [waiting, setWaiting] = useState(false);
  const [message, setMessage] = useState("");
  async function submit() {
    setWaiting(true);
    setMessage("");
    try {
      const credentials = { email: email.trim(), password };
      if (mode === "signIn") {
        const { error } = await cloud.auth.signInWithPassword(credentials);
        if (error) throw error;
      } else {
        const { data, error } = await cloud.auth.signUp(credentials);
        if (error) throw error;
        // 專案要求 email 確認時不會立即有 session。
        if (!data.session)
          setMessage("註冊完成，請到信箱點確認連結後登入，再等待管理者核准。");
      }
      setPassword("");
    } catch (e) {
      setMessage(cloudMessage((e as Error).message));
    } finally {
      setWaiting(false);
    }
  }
  return (
    <form
      className="login"
      onSubmit={(e) => {
        e.preventDefault();
        void submit();
      }}
    >
      <h2>{mode === "signIn" ? "登入" : "註冊"}</h2>
      <p>新帳號要先由管理者核准才能使用。</p>
      <label>
        <span>Email</span>
        <input
          type="email"
          autoComplete="username"
          autoCapitalize="none"
          spellCheck={false}
          required
          value={email}
          onChange={(e) => setEmail(e.target.value)}
        />
      </label>
      <label>
        <span>密碼</span>
        <input
          type="password"
          autoComplete={mode === "signIn" ? "current-password" : "new-password"}
          minLength={mode === "signUp" ? 8 : undefined}
          required
          value={password}
          onChange={(e) => setPassword(e.target.value)}
        />
      </label>
      <button disabled={waiting}>
        {waiting ? "處理中…" : mode === "signIn" ? "登入" : "註冊"}
      </button>
      <button
        type="button"
        disabled={waiting}
        onClick={() => {
          setMode(mode === "signIn" ? "signUp" : "signIn");
          setMessage("");
        }}
      >
        {mode === "signIn" ? "還沒有帳號？註冊" : "已有帳號？登入"}
      </button>
      {message && <p role="status">{message}</p>}
    </form>
  );
}

export async function signOut() {
  const { error } = await cloud.auth.signOut();
  if (error) throw new Error(cloudMessage(error.message));
}
