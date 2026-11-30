// HX-M7-plugin-api probe (P3-00): logs to $HOME/m7-plugin.log what a plugin can do to sessions. When the session
// whose prompt held M7_SPAWN has finished a turn, it tries once: ctx.session.synthetic into it, ctx.session.create
// with metadata plus .prompt, and a metadata write, logging each attempt's result or error. Measurement only.
import { appendFileSync } from "node:fs";

const file = (process.env.HOME ?? "/nonexistent") + "/m7-plugin.log";
const keys = (v: any): string[] => {
  if (!v || (typeof v !== "object" && typeof v !== "function")) return [];
  const proto = Object.getPrototypeOf(v);
  return [...Object.keys(v), ...(proto && proto !== Object.prototype && proto !== Function.prototype ? Object.getOwnPropertyNames(proto) : [])];
};
const text = (v: any): string => { try { return JSON.stringify(v) ?? String(v); } catch { return String(v); } };
const log = (...parts: any[]): void => {
  try { appendFileSync(file, JSON.stringify(["session", Date.now(), ...parts.map((p) => text(p).slice(0, 1500))]) + "\n"); } catch { /* best effort */ }
};
const sessionOf = (v: any, depth = 0): string | undefined => {
  if (!v || typeof v !== "object" || depth > 4) return undefined;
  if (typeof v.sessionID === "string") return v.sessionID;
  for (const c of Object.values(v)) { const s = sessionOf(c, depth + 1); if (s) return s; }
  return undefined;
};

// Tries each argument form in turn; logs what came back or what was thrown.
const attempt = async (label: string, fn: any, forms: any[][]): Promise<any> => {
  if (typeof fn !== "function") { log(label, "not a function"); return undefined; }
  for (const args of forms) {
    try { const r = await fn(...args); log(label, "ok", args, r ?? "(undefined)"); return r ?? true; }
    catch (e: any) { log(label, "threw", args, String(e?.message ?? e)); }
  }
  return undefined;
};

let spawn: string | undefined;
let done = false;
const act = async (ctx: any, id: string) => {
  const s = ctx.session;
  log("ctx.session keys", keys(s));
  const synthetic = { id: "msg_lw0123456789abcdef01234567", text: "M7_SYNTHETIC from the plugin", delivery: "steer" };
  await attempt("session.synthetic", s?.synthetic?.bind(s), [[{ sessionID: id, ...synthetic }], [id, synthetic]]);
  const child = await attempt("session.create", s?.create?.bind(s), [[{ metadata: { m7: "child" } }], [{ body: { metadata: { m7: "child" } } }]]);
  const childId = typeof child === "object" ? (child?.id ?? child?.data?.id) : undefined;
  log("child id", childId ?? "(none)");
  if (childId) await attempt("session.prompt", s?.prompt?.bind(s), [[{ sessionID: childId, text: "M7_CHILD hi" }], [childId, { text: "M7_CHILD hi" }]]);
  for (const name of ["update", "patch", "setMetadata", "metadata"]) {
    const meta = { m7: "spawn", m7Plugin: "wrote via " + name };
    await attempt("session." + name, s?.[name]?.bind(s), [[{ sessionID: id, metadata: meta }], [id, { metadata: meta }]]);
  }
  // R4: can a plugin publish its own event (rpc.<id>.<event> on /api/event)?
  const rpc = ctx.rpc;
  log("ctx.rpc keys", keys(rpc), typeof rpc);
  for (const name of keys(rpc)) {
    if (typeof rpc?.[name] !== "function") continue;
    await attempt("rpc." + name, rpc[name].bind(rpc), [["m7ping", { m7: 1 }], [{ type: "m7ping", data: { m7: 1 } }]]);
  }
};

const onEvent = (ctx: any, e: any) => {
  const type: string = e?.type ?? e?.payload?.type ?? "";
  const sid = sessionOf(e);
  if (!spawn && sid && text(e).includes("M7_SPAWN")) { spawn = sid; log("spawn session", sid, type); }
  if (!done && spawn && sid === spawn && type.endsWith("execution.succeeded")) {
    done = true;
    void act(ctx, spawn).catch((err: any) => log("act failed", String(err?.message ?? err)));
  }
};

const probe: any = async (ctx: any) => {
  log("called", import.meta.url, keys(ctx));
  let subscribed = false;
  try { if (typeof ctx?.event?.subscribe === "function") { ctx.event.subscribe((e: any) => onEvent(ctx, e)); subscribed = true; } }
  catch (err: any) { log("event.subscribe threw", String(err?.message ?? err)); }
  log("subscribed", subscribed);
  // Fallback trigger: a session context hook that sees M7_SPAWN acts 3 s later, after that turn has ended.
  try {
    const r = ctx?.session?.hook?.("context", async (a: any) => {
      if (spawn || !text(a).includes("M7_SPAWN")) return;
      spawn = sessionOf(a);
      log("spawn session (context hook)", spawn ?? "(none)");
      if (spawn && !done) { done = true; const id = spawn; setTimeout(() => { void act(ctx, id).catch((err: any) => log("act failed", String(err?.message ?? err))); }, 3000); }
    });
    log("session.hook(context) returned", r ?? "(undefined)");
  } catch (err: any) { log("session.hook(context) threw", String(err?.message ?? err)); }
  return subscribed ? {} : { event: async (a: any) => onEvent(ctx, a?.event ?? a) };
};
log("module evaluated", import.meta.url);
// 2.4.2's loader decodes the default export as { id, effect } or { id, setup } (binary scan, HX-M7-plugin-api).
export default { id: "m7-probe-session", setup: probe };
