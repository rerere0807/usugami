"use strict";
const element = id => document.getElementById(id);
const states = {
  ok: ["追従中", "描画中もホイールでスクロールできます。リンクを押すときは Ctrl + Alt + A で操作に戻ります。"],
  connecting: ["接続しています", "アプリで「ページ追従」をオンにしておいてください。"],
  picking: ["枠を選んでください", "この画面を閉じて、ページ内の青い枠をクリックします。Esc で中止できます。"],
  error: ["アプリに接続できません", "Usugami で「ページ追従」をオンにして、もう一度開始してください。"],
  expired: ["接続が切れました", "アプリで「ページ追従」を確認し、もう一度開始してください。"],
  busy: ["別のページが追従中です", "ほかのブラウザーで追従を停止してから、もう一度開始してください。"],
  badkey: ["接続先を確認できません", "キーは1回限りです。アプリで「接続キーをコピー」を押し、1分以内に貼り直して開始してください。"],
  nokey: ["初回の接続", "ページ全体を動かす場合は、キーを貼り付けたあとに「このページで開始」を押します。"],
  idle: ["追従は停止中です", "アプリで「ページ追従」をオンにして、追従する範囲を選びます。"],
  blocked: ["このページでは使えません", "通常のWebページで開いてください。設定画面、PDF、シークレットウィンドウでは使えません。"],
  removed: ["選んだ枠が見つかりません", "ページの表示が変わりました。もう一度、枠を選んでください。"],
  storage: ["キーを保存できません", "ブラウザーを再起動して、接続キーを登録し直してください。"]
};
let editing = false, busy = false, current = null, confirming = false, generation = 0;
function showStatus(result) {
  current = result;
  const state = Object.hasOwn(states, result.state) ? result.state : "error";
  element("statusCard").dataset.state = state;
  element("stateTitle").textContent = states[state][0];
  element("stateDetail").textContent = states[state][1];
  element("pairing").hidden = result.active || (result.paired && !editing && state !== "badkey");
  element("manage").hidden = !result.paired || result.active;
  element("change").textContent = editing ? "取消" : "変更";
  element("actions").hidden = !!result.active;
  element("stop").hidden = !result.active;
  for (const id of ["start", "pick", "stop", "change", "forget"]) element(id).disabled = busy;
}
function feedback(text) {
  element("message").textContent = text || "";
  element("message").hidden = !text;
}
function resetConfirm() { confirming = false; element("forget").textContent = "登録解除"; }
async function request(message) {
  const index = ++generation;
  try {
    const result = await chrome.runtime.sendMessage(message);
    if (index !== generation || !result) return;
    if (message.type === "usugami-start" && result.active && result.paired && !result.invalid) {
      editing = false;
      element("key").value = "";
    }
    if (result.invalid) feedback("32文字の接続キーを貼り付けてください。");
    showStatus(result);
    if (message.pick && result.active) window.close();
  } catch (_) {
    if (index === generation) showStatus({ state: "error", paired: current?.paired, active: false });
  }
}
async function change(message) {
  if (busy) return;
  busy = true; resetConfirm(); feedback("");
  if (current) showStatus(current);
  try { await request(message); }
  finally { busy = false; if (current) showStatus(current); }
}
function start(pick) {
  const message = { type: "usugami-start", pick };
  if (!element("pairing").hidden) {
    const value = element("key").value.trim().toLowerCase();
    if (!/^[a-f0-9]{32}$/.test(value)) {
      feedback("アプリからコピーした32文字の接続キーを貼り付けてください。");
      element("key").focus(); return;
    }
    message.key = value;
    element("key").value = "";
  }
  void change(message);
}
element("settings").addEventListener("submit", event => { event.preventDefault(); start(false); });
element("pick").addEventListener("click", () => start(true));
element("stop").addEventListener("click", () => change({ type: "usugami-stop" }));
element("change").addEventListener("click", () => {
  resetConfirm(); editing = !editing; feedback(""); element("key").value = ""; showStatus(current);
  if (editing) element("key").focus();
});
element("forget").addEventListener("click", () => {
  if (!confirming) {
    confirming = true; element("forget").textContent = "解除する";
    feedback("解除すると次回は接続キーの入力が必要です。もう一度押すと解除します。");
    return;
  }
  editing = false; element("key").value = "";
  void change({ type: "usugami-forget" });
});
function refresh() { if (!busy) void request({ type: "usugami-status" }); }
window.addEventListener("pagehide", () => { element("key").value = ""; });
refresh();
setInterval(refresh, 1000);
