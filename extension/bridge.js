"use strict";

// This file runs exclusively in the extension service worker. No key or proof is exposed to a tab.
const UsugamiBridge = (() => {
  const endpoint = "http://127.0.0.1:47831/v2/";
  const encoder = new TextEncoder();
  const hex = input => Array.from(new Uint8Array(input), b => b.toString(16).padStart(2, "0")).join("");
  const random = () => hex(crypto.getRandomValues(new Uint8Array(16)));
  const validKey = key => typeof key === "string" && key.length === 32 && /^[0-9a-f]{32}$/.test(key);
  const input = value => encoder.encode("usugami/2\n" + value);
  const sign = async (key, value) => hex(await crypto.subtle.sign("HMAC", key, input(value)));
  async function accepts(key, value, mac) {
    if (typeof mac !== "string" || !/^[a-f0-9]{64}$/.test(mac)) return false;
    const bytes = Uint8Array.from(mac.match(/../g), b => parseInt(b, 16));
    return crypto.subtle.verify("HMAC", key, bytes, input(value));
  }
  async function importKey(value) {
    if (!validKey(value)) throw new Error("nokey");
    return crypto.subtle.importKey("raw", encoder.encode(value), { name: "HMAC", hash: "SHA-256" }, false, ["sign", "verify"]);
  }
  // Only a random public ID and a non-extractable CryptoKey survive a worker restart.
  function keyStore(operation, value) {
    return new Promise((resolve, reject) => {
      const open = indexedDB.open("usugami-pairing", 1);
      open.onupgradeneeded = () => open.result.createObjectStore("keys");
      open.onerror = open.onblocked = () => reject(new Error("storage"));
      open.onsuccess = () => {
        const db = open.result;
        const tx = db.transaction("keys", operation === "read" ? "readonly" : "readwrite");
        const store = tx.objectStore("keys");
        const request = operation === "read" ? store.get("pair") : operation === "write" ? store.put(value, "pair") : store.delete("pair");
        tx.oncomplete = () => { db.close(); resolve(request.result); };
        tx.onabort = () => { db.close(); reject(new Error("storage")); };
      };
    });
  }
  async function loadKey() {
    await chrome.storage.local.setAccessLevel({ accessLevel: "TRUSTED_CONTEXTS" });
    await chrome.storage.session.setAccessLevel({ accessLevel: "TRUSTED_CONTEXTS" });
    // v1 credentials were plaintext and must not be accepted as v2 credentials.
    await chrome.storage.local.remove("connectionKey");
    const saved = await keyStore("read");
    if (saved && validKey(saved.id) && saved.key?.type === "secret" && saved.key.extractable === false &&
        saved.key.algorithm.name === "HMAC" && saved.key.algorithm.hash.name === "SHA-256") return saved;
    if (saved) await keyStore("delete");
    return null;
  }
  // Wrap the per-browser HMAC key to a one-use private key. The clipboard code only proves
  // possession, it is never transmitted or stored. No page data is sent before authentication.
  async function pair(code, signal) {
    const origin = "chrome-extension://" + chrome.runtime.id;
    const id = random();
    const kp = await crypto.subtle.generateKey({
      name: "RSA-OAEP", modulusLength: 2048, publicExponent: new Uint8Array([1, 0, 1]), hash: "SHA-256"
    }, false, ["wrapKey", "unwrapKey"]);
    const pub = await crypto.subtle.exportKey("jwk", kp.publicKey);
    const body = id + pub.n.replace(/-/g, "+").replace(/_/g, "/") + "==";
    const input = ["pair", origin, body].join("\n");
    const mac = await sign(code, "request\n" + input);
    const { result, proof } = await post("pair", body, { "X-Usugami-Proof": mac }, signal);
    if (typeof result !== "string" || !/^[a-zA-Z0-9+/]{342}==$/.test(result) ||
        !await accepts(code, "response\n" + input + "\n" + result, proof)) throw new Error("badkey");
    const bytes = Uint8Array.from(atob(result), c => c.charCodeAt(0));
    const key = await crypto.subtle.unwrapKey("raw", bytes, kp.privateKey, "RSA-OAEP",
      { name: "HMAC", hash: "SHA-256" }, false, ["sign", "verify"]);
    return { id, key };
  }
  async function post(route, body, headers, signal) {
    const ctl = new AbortController();
    const cancel = () => ctl.abort();
    if (signal.aborted) throw new Error("stopped");
    signal.addEventListener("abort", cancel, { once: true });
    const timer = setTimeout(cancel, route === "wheel" ? 2600 : 1800);
    try {
      const response = await fetch(endpoint + route, {
        method: "POST", signal: ctl.signal, redirect: "error", credentials: "omit", cache: "no-store",
        referrerPolicy: "no-referrer", headers: { "Content-Type": "application/json", ...headers }, body
      });
      if (response.status === 409) throw new Error("busy");
      if (response.status !== 204) throw new Error(response.status === 403 ? (route === "pair" ? "badkey" : "expired") : "error");
      return { result: response.headers.get("X-Usugami-Result"), proof: response.headers.get("X-Usugami-Proof") };
    } finally {
      clearTimeout(timer);
      signal.removeEventListener("abort", cancel);
    }
  }
  async function connect(credential, signal) {
    if (!credential || !validKey(credential.id) || !credential.key) throw new Error("nokey");
    const { key } = credential;
    const nonce = credential.id + random();
    const { result: id, proof } = await post("hello", nonce, {}, signal);
    if (!validKey(id) || !await accepts(key, "hello\n" + nonce + "\n" + id, proof)) throw new Error("badkey");
    let scrollSeq = 0, wheelSeq = 0;
    async function send(route, data, override) {
      if (!["scroll", "wheel", "stop"].includes(route)) throw new Error("invalid");
      const seq = String(route === "wheel" ? ++wheelSeq : ++scrollSeq);
      const body = JSON.stringify(data);
      const signed = [route, id, seq, body].join("\n");
      const mac = await sign(key, "request\n" + signed);
      const { result, proof } = await post(route, body, {
        "X-Usugami-Session": id, "X-Usugami-Sequence": seq, "X-Usugami-Proof": mac
      }, override || signal);
      if (typeof result !== "string" || result.length > 16 ||
          !await accepts(key, "response\n" + signed + "\n" + result, proof)) throw new Error("badkey");
      if (route !== "wheel") {
        if (result !== "ok") throw new Error("error");
        return;
      }
      if (!/^-?\d{1,4},-?\d{1,4}$/.test(result)) throw new Error("error");
      const [dx, dy] = result.split(",").map(Number);
      if (Math.abs(dx) > 2400 || Math.abs(dy) > 2400) throw new Error("error");
      return { dx, dy };
    }
    return { send };
  }
  return { random, validKey, importKey, pair, loadKey, saveKey: key => keyStore("write", key), forget: () => keyStore("delete"), connect };
})();
