import { useCallback, useEffect, useState } from "react";
import {
  listMembers,
  roleLabels,
  statusLabels,
  updateMember,
  type Member,
  type Role,
  type Status,
} from "./access";

const taipeiDay = (value: string) =>
  new Intl.DateTimeFormat("zh-TW", {
    timeZone: "Asia/Taipei",
    dateStyle: "long",
  }).format(new Date(value));

export function MemberRow({
  member,
  self,
  busy,
  onChange,
}: {
  member: Member;
  self: boolean;
  busy: boolean;
  onChange: (role: Role, status: Status) => void;
}) {
  const { role, status } = member;
  return (
    <li className="member-row">
      <div>
        <strong>
          {member.display_name}
          {self && "（你）"}
        </strong>
        <span> {member.email}</span>
        <span> · 申請於 {taipeiDay(member.created_at)}</span>
      </div>
      <div>
        <span className={`member-pill ${role}`}>{roleLabels[role]}</span>{" "}
        <span className={`member-pill ${status}`}>{statusLabels[status]}</span>
      </div>
      <div>
        {self ? (
          <small>自己的權限不能自行變更</small>
        ) : (
          <>
            {status !== "active" && (
              <button
                disabled={busy}
                onClick={() => onChange("member", "active")}
              >
                {status === "pending" ? "核准" : "恢復使用"}
              </button>
            )}
            {status === "active" && (
              <button
                disabled={busy}
                onClick={() =>
                  onChange(role === "owner" ? "member" : "owner", "active")
                }
              >
                {role === "owner" ? "改為一般使用者" : "設為管理者"}
              </button>
            )}
            {status !== "disabled" && (
              <button
                disabled={busy}
                onClick={() => onChange("member", "disabled")}
              >
                {status === "pending" ? "拒絕" : "停用"}
              </button>
            )}
          </>
        )}
      </div>
    </li>
  );
}

export default function Members({ selfId }: { selfId: string }) {
  const [members, setMembers] = useState<Member[]>([]);
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState("");
  const refresh = useCallback(async () => {
    setBusy(true);
    try {
      setMembers(await listMembers());
      setMessage("");
    } catch (e) {
      setMessage((e as Error).message);
    } finally {
      setBusy(false);
    }
  }, []);
  useEffect(() => {
    void refresh();
  }, [refresh]);
  async function change(member: Member, role: Role, status: Status) {
    setBusy(true);
    try {
      await updateMember(member, role, status);
      setMembers(await listMembers());
      setMessage("");
    } catch (e) {
      setMessage((e as Error).message);
    } finally {
      setBusy(false);
    }
  }
  const pending = members.filter((m) => m.status === "pending").length;
  return (
    <section className="members">
      <h2>帳號管理{pending > 0 && `（${pending} 筆待核准）`}</h2>
      <button disabled={busy} onClick={() => void refresh()}>
        重新整理
      </button>
      {message && <p role="status">{message}</p>}
      <ul>
        {members.map((m) => (
          <MemberRow
            key={m.user_id}
            member={m}
            self={m.user_id === selfId}
            busy={busy}
            onChange={(role, status) => void change(m, role, status)}
          />
        ))}
      </ul>
    </section>
  );
}
