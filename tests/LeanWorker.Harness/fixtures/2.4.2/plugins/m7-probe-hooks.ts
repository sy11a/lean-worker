// HX-M7-plugin-api probe (P3-00): logs to $HOME/m7-plugin.log (the harness's temp home) how opencode calls a local
// plugin, the shape of what it gets, and which hooks fire with what. Measurement only; never shipped.
// It registers each candidate hook name on every `hook` function the context offers and logs whether that was
// accepted; `execute.before`-like hooks throw for a call whose arguments hold M7_REFUSE; env-like hooks add
// M7_PLUGIN_ENV and remove OPENCODE_PASSWORD from any `env` object they get.
import { appendFileSync } from "node:fs";

const file = (process.env.HOME ?? "/nonexistent") + "/m7-plugin.log";
const shape = (v: any, depth = 0): any => {
  if (typeof v === "function") return "fn(" + v.length + ")";
  if (typeof v === "string") return v.length > 300 ? v.slice(0, 300) + "..." : v;
  if (v === null || typeof v !== "object") return v;
  if (depth >= 3) return Array.isArray(v) ? "[array " + v.length + "]" : "{object}";
  if (Array.isArray(v)) return v.slice(0, 5).map((x) => shape(x, depth + 1));
  const out: Record<string, any> = {};
  const proto = Object.getPrototypeOf(v);
  const names = [...Object.keys(v), ...(proto && proto !== Object.prototype ? Object.getOwnPropertyNames(proto) : [])];
  for (const k of names.slice(0, 60)) {
    if (k === "constructor") continue;
    try { out[k] = shape(v[k], depth + 1); } catch { out[k] = "(throws)"; }
  }
  return out;
};
const log = (...parts: any[]): void => {
  try { appendFileSync(file, JSON.stringify(["hooks", Date.now(), ...parts.map((p) => shape(p))]) + "\n"); } catch { /* best effort */ }
};
const text = (v: any): string => { try { return JSON.stringify(v) ?? ""; } catch { return String(v); } };

const handler = (where: string) => async (...args: any[]) => {
  log("fired", where, args);
  for (const a of args) {
    for (const o of [a, a?.output, a?.input]) {
      if (o && typeof o === "object" && o.env && typeof o.env === "object") {
        o.env.M7_PLUGIN_ENV = where;
        delete o.env.OPENCODE_PASSWORD;
      }
    }
  }
  if (/before/.test(where) && text(args).includes("M7_REFUSE")) {
    log("throwing", where);
    throw new Error("M7 probe refuses this call");
  }
};

const names = ["execute.before", "execute.after", "context", "compaction", "generate", "evaluate", "env", "shell.env", "tool.execute.before", "chat.params", "system"];
let events = 0;
const probe: any = async (ctx: any, ...rest: any[]) => {
  log("called", { meta: import.meta.url, restCount: rest.length, ctx });
  for (const [member, value] of Object.entries(ctx ?? {})) {
    const hook = (value as any)?.hook;
    if (typeof hook !== "function") continue;
    for (const name of names) {
      try { const r = hook.call(value, name, handler(member + ".hook(" + name + ")")); log("registered", member + ".hook(" + name + ")", r); }
      catch (e: any) { log("refused", member + ".hook(" + name + ")", String(e?.message ?? e)); }
    }
  }
  try {
    const r = ctx?.event?.subscribe?.((e: any) => { if (events++ < 400) log("event.subscribe", e?.type ?? e?.payload?.type ?? "(no type)"); });
    log("event.subscribe returned", r ?? "(undefined)", typeof ctx?.event?.subscribe);
  } catch (e: any) { log("event.subscribe threw", String(e?.message ?? e)); }
  return {
    "tool.execute.before": handler("v1:tool.execute.before"),
    "shell.env": handler("v1:shell.env"),
    "experimental.session.compacting": handler("v1:experimental.session.compacting"),
    event: async (a: any) => { if (events++ < 400) log("v1:event", a?.event?.type ?? "(no type)"); },
  };
};
log("module evaluated", import.meta.url);
// 2.4.2's loader decodes the default export as { id, effect } or { id, setup } (binary scan, HX-M7-plugin-api).
export default { id: "m7-probe-hooks", setup: probe };
