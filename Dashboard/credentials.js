"use strict";

function accountName(value) {
  const match = /^(?:[^\\/@]+\\)?([^\\/@]+)(?:@[^\\/@]+)?$/.exec(value.trim());
  return match ? match[1].trim() : "";
}

// Each login or upgrade uses a fresh challenge from its own same-origin endpoint.
async function encryptCredentials(userName, password, keyUrl = "/_wnginx/auth/key") {
  const response = await fetch(keyUrl, {
    cache:"no-store", redirect:"error", signal:AbortSignal.timeout(15000)
  });
  const key = await response.json();
  if (!response.ok) throw Object.assign(new Error(), {loginError:key.error || "无法获取登录公钥。"});
  const data = new TextEncoder().encode(JSON.stringify({challenge:key.challenge, userName, password}));
  if (data.length > key.maxBytes) throw Object.assign(new Error(), {loginError:"账号或密码过长，无法加密。"});
  const spki = atob(key.publicKey);
  if (crypto.subtle) {
    const publicKey = await crypto.subtle.importKey("spki", Uint8Array.from(spki, c => c.charCodeAt(0)),
      {name:"RSA-OAEP", hash:"SHA-256"}, false, ["encrypt"]);
    const cipher = await crypto.subtle.encrypt({name:"RSA-OAEP"}, publicKey, data);
    return {encrypted:btoa(String.fromCharCode(...new Uint8Array(cipher)))};
  }

  // HTTP LAN origins lack SubtleCrypto. Load the bundled Forge library only
  // here and use the browser's secure random source for the OAEP seed.
  await import("/_wnginx/vendor/forge.min.js");
  const forge = window.forge;
  const publicKey = forge.pki.publicKeyFromAsn1(forge.asn1.fromDer(spki));
  const cipher = publicKey.encrypt(String.fromCharCode(...data), "RSA-OAEP", {
    md:forge.md.sha256.create(),
    seed:String.fromCharCode(...crypto.getRandomValues(new Uint8Array(32)))
  });
  return {encrypted:btoa(cipher)};
}
