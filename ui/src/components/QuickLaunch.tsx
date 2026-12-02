import { useEffect, useState } from "react";
import type { ClientCommand, LaunchAction, LaunchView, StartedSession } from "../types";
import { fetchJobs, fetchLaunch, startLaunch } from "../api";
import { ago } from "../format";

/** posix / powerShell: copy the whole ssh command. app: a terminal app (Termius, Blink) that can't
 * run one, so harbor starts the session on the host and the app attaches. */
type Mode = "posix" | "powerShell" | "app";
const MODE_KEY = "harbor.launchShell";
const initialMode = (): Mode => {
  try { const s = localStorage.getItem(MODE_KEY); if (s === "posix" || s === "powerShell" || s === "app") return s; } catch { /* no storage */ }
  if (/iPhone|iPad|Android/i.test(navigator.userAgent) || (navigator.maxTouchPoints > 1 && /Macintosh/.test(navigator.userAgent))) return "app";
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

type Started = StartedSession & { label: string; state: "starting" | "running" | "failed"; output?: string };

/** Follow the launch job until the agent reports it (or a minute passes). */
async function follow(machineId: number, id: number, signal: { live: boolean }): Promise<{ ok: boolean; output?: string } | undefined> {
  for (let i = 0; i < 30 && signal.live; i++) {
    await new Promise((r) => setTimeout(r, 2000));
    const job = (await fetchJobs(machineId).catch(() => [])).find((j) => j.id === id);
    if (job?.finishedAt) return { ok: job.ok === true, output: job.output };
  }
  return undefined;
}

/** Commands to open a shell or a coding agent in this checkout, from a terminal on the device you hold. */
export function QuickLaunch({ machineId, machine, path, now }: { machineId: number; machine: string; path: string; now: number }) {
  const [view, setView] = useState<LaunchView>();
  const [err, setErr] = useState<string>();
  const [mode, setMode] = useState<Mode>(initialMode);
  const [started, setStarted] = useState<Started>();
  const [reload, setReload] = useState(0);
  useEffect(() => {
    let live = true;
    fetchLaunch(machineId, path).then((v) => live && setView(v), (e: Error) => live && setErr(e.message));
    return () => { live = false; };
  }, [machineId, path, reload]);
  useEffect(() => {
    if (started?.state !== "starting") return;
    const signal = { live: true };
    void follow(machineId, started.id, signal).then((r) => {
      if (!signal.live) return;
      setStarted((s) => s && s.id === started.id
        ? { ...s, state: r && !r.ok ? "failed" : "running", output: r && !r.ok ? r.output : undefined } : s);
      setReload((n) => n + 1);
    });
    return () => { signal.live = false; };
  }, [machineId, started?.id, started?.state]);
  const pick = (m: Mode) => { setMode(m); try { localStorage.setItem(MODE_KEY, m); } catch { /* no storage */ } };
  const cmd = (c: ClientCommand) => (mode === "powerShell" ? c.powerShell : c.posix);
  const start = (a: LaunchAction) =>
    startLaunch(machineId, path, a.id).then(
      (s) => setStarted({ ...s, label: a.label, state: "starting" }),
      (e: Error) => setStarted({ id: 0, session: "", attach: "", label: a.label, state: "failed", output: e.message }));

  if (err) return <div className="qlaunch"><span className="label">quick launch</span> <span className="dim2">{err}</span></div>;
  if (!view) return <div className="qlaunch"><span className="label">quick launch</span> <span className="dim2">loading…</span></div>;
  const app = mode === "app";
  const openApp = <a className="btn" href={view.ssh}>open terminal app</a>;
  return (
    <div className="qlaunch">
      <div className="qhead">
        <span className="label">quick launch · runs on <b>{machine}</b></span>
        <span className="qshell" role="group" aria-label="your terminal">
          <button className={`chip ${mode === "posix" ? "on" : ""}`} aria-pressed={mode === "posix"} onClick={() => pick("posix")}>mac / linux</button>
          <button className={`chip ${mode === "powerShell" ? "on" : ""}`} aria-pressed={mode === "powerShell"} onClick={() => pick("powerShell")}>powershell</button>
          <button className={`chip ${app ? "on" : ""}`} aria-pressed={app} onClick={() => pick("app")}>terminal app</button>
        </span>
      </div>
      {started && (
        <div className={`qstarted ${started.state}`} role="status">
          {started.state === "failed"
            ? <span><b>{started.label}</b> didn't start: <span className="dim2">{started.output ?? "no reason given"}</span></span>
            : <span><b>{started.label}</b> {started.state === "starting" ? `starting on ${machine}…` : `is running on ${machine}`}{" "}
                <span className="mono dim">{started.session.replace(/^harbor-/, "")}</span></span>}
          {started.state !== "failed" && <span className="qbtns">{openApp}<CopyButton text={started.attach} label="copy attach" /></span>}
        </div>
      )}
      <ul className="qactions">
        {view.actions.map((a) => (
          <li key={a.id} className={a.available ? "" : "off"}>
            <span><b>{a.label}</b> <span className="dim2">{a.subtitle}</span></span>
            {!a.available ? <span className="dim2">not found on {machine}</span>
              : app ? (view.tmux ? <button className="btn" onClick={() => void start(a)}>start on host</button> : <span className="dim2">needs tmux</span>)
              : a.command && <CopyButton text={cmd(a.command)} label="copy command" />}
          </li>
        ))}
        {!app && (
          <li>
            <span><b>Open in VS Code</b> <span className="dim2">Remote - SSH on this device</span></span>
            <a className="btn" href={view.vsCode}>open</a>
          </li>)}
      </ul>
      {view.tmux
        ? view.sessions.length > 0 && (
          <ul className="qactions">
            {view.sessions.map((s) => (
              <li key={s.session.name}>
                <span><b>Reconnect</b> <span className="mono dim">{s.session.name.replace(/^harbor-/, "")}</span>{" "}
                  <span className="dim2">{ago(s.session.created, now)} ago{s.session.attached ? " · attached elsewhere" : ""}</span></span>
                <CopyButton text={app ? s.attach : cmd(s.command)} label={app ? "copy attach" : "copy command"} />
              </li>
            ))}
          </ul>)
        : <p className="dim2 qnote">{machine} has no tmux, so a session ends when this device disconnects. Install tmux there to keep sessions and reconnect.</p>}
      {app
        ? <p className="dim2 qnote">Start a session here, then {openApp} to connect as <span className="mono">{view.destination}</span> and paste the attach command.</p>
        : <p className="dim2 qnote">Runs in your terminal as <span className="mono">{view.destination}</span>, with this device's own ssh keys.</p>}
    </div>
  );
}
