import { useEffect, useState } from "react";
import type { ClientCommand, LaunchView } from "../types";
import { fetchLaunch } from "../api";
import { ago } from "../format";

type Shell = "posix" | "powerShell";
const SHELL_KEY = "harbor.launchShell";
const initialShell = (): Shell => {
  try { const s = localStorage.getItem(SHELL_KEY); if (s === "posix" || s === "powerShell") return s; } catch { /* no storage */ }
  return /Windows/i.test(navigator.userAgent) ? "powerShell" : "posix";
};

function CopyButton({ text, label }: { text: string; label: string }) {
  const [done, setDone] = useState(false);
  const copy = async () => {
    try { await navigator.clipboard.writeText(text); setDone(true); setTimeout(() => setDone(false), 1500); }
    catch { window.prompt("Copy this command:", text); }
  };
  return <button className="btn" onClick={() => void copy()} title={text}>{done ? "copied" : label}</button>;
}

/** Commands to open a shell or a coding agent in this checkout, from a terminal on the device you hold. */
export function QuickLaunch({ machineId, machine, path, now }: { machineId: number; machine: string; path: string; now: number }) {
  const [view, setView] = useState<LaunchView>();
  const [err, setErr] = useState<string>();
  const [shell, setShell] = useState<Shell>(initialShell);
  useEffect(() => {
    let live = true;
    fetchLaunch(machineId, path).then((v) => live && setView(v), (e: Error) => live && setErr(e.message));
    return () => { live = false; };
  }, [machineId, path]);
  const pick = (s: Shell) => { setShell(s); try { localStorage.setItem(SHELL_KEY, s); } catch { /* no storage */ } };
  const cmd = (c: ClientCommand) => (shell === "posix" ? c.posix : c.powerShell);

  if (err) return <div className="qlaunch"><span className="label">quick launch</span> <span className="dim2">{err}</span></div>;
  if (!view) return <div className="qlaunch"><span className="label">quick launch</span> <span className="dim2">loading…</span></div>;
  return (
    <div className="qlaunch">
      <div className="qhead">
        <span className="label">quick launch · runs on <b>{machine}</b></span>
        <span className="qshell" role="group" aria-label="your terminal">
          <button className={`chip ${shell === "posix" ? "on" : ""}`} aria-pressed={shell === "posix"} onClick={() => pick("posix")}>mac / linux</button>
          <button className={`chip ${shell === "powerShell" ? "on" : ""}`} aria-pressed={shell === "powerShell"} onClick={() => pick("powerShell")}>powershell</button>
        </span>
      </div>
      <ul className="qactions">
        {view.actions.map((a) => (
          <li key={a.id} className={a.available ? "" : "off"}>
            <span><b>{a.label}</b> <span className="dim2">{a.subtitle}</span></span>
            {a.command ? <CopyButton text={cmd(a.command)} label="copy command" /> : <span className="dim2">not found on {machine}</span>}
          </li>
        ))}
        <li>
          <span><b>Open in VS Code</b> <span className="dim2">Remote - SSH on this device</span></span>
          <a className="btn" href={view.vsCode}>open</a>
        </li>
      </ul>
      {view.tmux
        ? view.sessions.length > 0 && (
          <ul className="qactions">
            {view.sessions.map((s) => (
              <li key={s.session.name}>
                <span><b>Reconnect</b> <span className="mono dim">{s.session.name.replace(/^harbor-/, "")}</span>{" "}
                  <span className="dim2">{ago(s.session.created, now)} ago{s.session.attached ? " · attached elsewhere" : ""}</span></span>
                <CopyButton text={cmd(s.command)} label="copy command" />
              </li>
            ))}
          </ul>)
        : <p className="dim2 qnote">{machine} has no tmux, so a session ends when this device disconnects. Install tmux there to keep sessions and reconnect.</p>}
      <p className="dim2 qnote">Runs in your terminal as <span className="mono">{view.destination}</span>, with this device's own ssh keys.</p>
    </div>
  );
}
