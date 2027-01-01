"use strict";
const $ = id => document.getElementById(id);
const kinds = { node: "Node.js", bun: "Bun", python: "Python", exe: "本机程序", proxy: "已有端口", static: "静态目录" };
const labels = { running: "运行中", active: "已启用", disabled: "已停用", stopped: "已停止", exited: "已退出" };
const running = service => ["running", "active"].includes(service.state);
const managed = kind => !["static", "proxy"].includes(kind);
let state, editing, filter = "all", revision = 0, toastTimeout, busy = false;
let initialArgs, initialEnv;

async function api(path, body, signal) {
  // Uploading and backing up a site can outlive the timeout used for panel queries.
  const multipart = body instanceof FormData;
  const init = { cache: "no-store", signal: signal ?? (multipart ? undefined : AbortSignal.timeout(20000)) };
  if (body !== undefined) {
    init.method = "POST";
    init.headers = { "X-Wnginx": "1" };
    if (!multipart) init.headers["Content-Type"] = "application/json";
    init.body = multipart ? body : JSON.stringify(body);
  }
  const response = await fetch("/api/" + path, init);
  const data = await response.json().catch(() => null);
  if (!response.ok) {
    const error = new Error((data?.error || "请求失败，HTTP " + response.status) +
      (data?.source ? "（来源：" + data.source + "）" : ""));
    error.status = response.status;
    error.saved = data?.saved === true;
    throw error;
  }
  return data;
}

function message(id, text = "") {
  $(id).textContent = text;
  $(id).hidden = !text;
}
function toast(text) {
  clearTimeout(toastTimeout);
  message("toast", text);
  toastTimeout = setTimeout(() => message("toast"), 2800);
}
async function copy(text) {
  try {
    await navigator.clipboard.writeText(text);
    toast("已复制访问地址");
  } catch {
    window.prompt("请手动复制访问地址", text);
  }
}

function element(tag, cls, text) {
  const node = document.createElement(tag);
  if (cls) node.className = cls;
  if (text != null) node.textContent = text;
  return node;
}
function icon(name) {
  const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
  const use = document.createElementNS(svg.namespaceURI, "use");
  svg.setAttribute("class", "icon");
  svg.setAttribute("aria-hidden", "true");
  use.setAttribute("href", "#i-" + name);
  svg.append(use);
  return svg;
}
function button(name, title, action, cls = "") {
  const node = element("button", "icon-btn " + cls);
  node.title = title;
  node.setAttribute("aria-label", title);
  node.append(icon(name));
  node.onclick = action;
  return node;
}
function routeUrl(prefix, slash = true) {
  const url = new URL(state.listen);
  const local = location.hostname === "localhost" || location.hostname.startsWith("127.");
  if (url.hostname === "0.0.0.0") url.hostname = local ? "127.0.0.1" : location.hostname;
  else if (!local && url.hostname.startsWith("127.")) return null;
  url.pathname = slash && prefix !== "/" ? prefix + "/" : prefix;
  return url.href;
}

const compact = new Intl.NumberFormat("zh-CN", { notation: "compact", maximumFractionDigits: 1 });
function stats({ clicks = 0, visits = 0, heat = 0 }) {
  const short = n => n >= 10000 ? compact.format(n) : String(n);
  const summary = element("div", "stats");
  const exact = "累计点击 " + clicks + "，累计访问 " + visits + "，含今天在内近 7 天访问 " + heat;
  summary.title = exact;
  summary.setAttribute("aria-label", exact);
  summary.append("点击 ", element("b", "", short(clicks)), " · 访问 ", element("b", "", short(visits)),
    element("small", "", "近 7 天访问 " + short(heat)));
  return summary;
}

function renderTagSummary(container, tags, query = "") {
  container.replaceChildren();
  container.hidden = !tags.length;
  if (!tags.length) return;
  container.title = tags.join("、");
  // Keep matching tags visible even when the full list doesn't fit in a row.
  const matches = query ? tags.filter(tag => tag.toLowerCase().includes(query)) : [];
  const shown = [...new Set([...matches, ...tags])].slice(0, 2);
  for (const tag of shown) container.append(element("span", "truncate", tag));
  if (tags.length > shown.length) container.append(element("span", "more-tags", "+" + (tags.length - shown.length)));
}

function serviceRow(service, query) {
  const { config: c, state: status, pid, exitCode, maintenanceStatus } = service;
  const live = running(service);
  const row = element("tr");
  const name = element("div", "name");
  const glyph = element("span", "type " + c.kind);
  glyph.append(icon(managed(c.kind) ? "process" : c.kind === "static" ? "folder" : "proxy"));
  const title = element("div");
  const heading = element("strong", "truncate", c.name);
  heading.title = c.name;
  title.append(heading, element("small", "truncate", kinds[c.kind] + (service.packageRoot ? " · ZIP" : "") +
    (c.autoStart ? " · 自动启动" : "")));
  if (c.tags?.length) {
    const summary = element("div", "service-tags");
    renderTagSummary(summary, c.tags, query);
    title.append(summary);
  }
  name.append(glyph, title);
  row.insertCell().append(name);

  const statusCell = row.insertCell();
  statusCell.append(element("span", "status " + (live ? "live" : status), labels[status] || status));
  if (pid != null) statusCell.append(element("small", "mono", "PID " + pid));
  if (exitCode != null) statusCell.append(element("small", "", "退出码 " + exitCode));

  const route = element("div", "route");
  const direct = c.routeMode === "redirect";
  const url = routeUrl(c.prefix, !direct && c.redirectSlash !== false);
  const prefix = element("code", "truncate", c.prefix);
  if (url) {
    const link = element("a");
    link.href = url;
    link.title = "打开 " + url;
    link.target = "_blank";
    link.rel = "noopener noreferrer";
    link.append(prefix, icon("open"));
    route.append(link, button("copy", "复制访问地址", () => copy(url), "small"));
  } else route.append(prefix);
  const routeCell = row.insertCell();
  routeCell.append(route);
  const path = "services/" + encodeURIComponent(c.id) + "/";
  const scheduled = maintenanceStatus === "scheduled";
  const maintenance = maintenanceStatus && c.maintenance;
  const pauseAction = !maintenance ? "暂停路由" : scheduled ? "取消预约" : "恢复路由";
  const managePause = () => openPause(c, path, maintenance, pauseAction);
  if (maintenance) {
    const details = element("button", "route-maintenance " + maintenanceStatus, scheduled ? "已预约维护" : "路由已暂停");
    details.title = panelDate.format(new Date(maintenance.start)) + " 至 " + panelDate.format(new Date(maintenance.end)) +
      "\n" + maintenance.reason + "\n点击查看或修改维护安排";
    details.onclick = managePause;
    routeCell.append(details);
  }

  const target = c.kind === "static" ? c.entry : (direct ? "网关 IP:" : "127.0.0.1:") + c.port;
  const address = element("code", "truncate", target);
  address.title = target;
  const hint = c.kind === "static" ? (c.spa ? "单页应用" : "静态文件") + (c.directoryBrowsing ? " · 目录浏览" : "")
    : direct ? "307 端口跳转" : c.prefix === "/" ? "根路径" : c.stripPrefix ? "移除前缀" : "保留前缀";
  row.insertCell().append(address, element("small", "", hint));
  row.insertCell().append(stats(service));

  const controls = element("div", "controls flex");
  const toggle = live ? "stop" : "start";
  const caption = managed(c.kind) ? (live ? "停止" : "启动") : (live ? "停用" : "启用");
  controls.append(button(toggle, caption, () => mutate(path + toggle, {}, "已" + caption + " " + c.name), toggle));
  if (managed(c.kind)) {
    controls.append(button("refresh", "重启", () => mutate(path + "restart", {}, "已重启 " + c.name)));
  }
  controls.append(button(!maintenance ? "pause" : scheduled ? "unschedule" : "resume", pauseAction, managePause, "pause"));
  if (service.packageRoot) controls.append(button("folder", "浏览网站文件", () => openSiteFiles(c)));
  controls.append(
    button("key", "管理 API Key", () => openApiKeys(c)),
    button("logs", "查看日志", () => viewLogs(c)),
    button("edit", service.packageRoot ? "编辑服务或更新 ZIP" : "编辑", () => openEditor(c)),
    button("delete", "删除", () => confirmChange(
      "删除服务？", "将移除“" + c.name + "”的配置和全部 API Key，停止对应的托管进程或路由，保留本机文件。",
      "删除", () => mutate(path + "delete", {}, "已删除 " + c.name, $("confirm")), true), "remove")
  );
  row.insertCell().append(controls);
  return row;
}

function render() {
  if (!state) return;
  const all = state.services;
  const up = all.filter(running).length;
  const count = { all: all.length, up, down: all.length - up };
  for (const item of $("filters").children) {
    item.setAttribute("aria-pressed", String(item.dataset.filter === filter));
    item.querySelector("span").textContent = count[item.dataset.filter];
  }
  const query = $("search").value.trim().toLowerCase();
  const visible = all.filter(service => {
    const c = service.config;
    return (filter === "all" || running(service) === (filter === "up"))
      && [c.name, c.cardTitle, c.cardDescription, c.prefix, c.entry, c.port || "", kinds[c.kind], ...(c.tags || [])]
        .some(value => String(value ?? "").toLowerCase().includes(query));
  });
  $("loading").hidden = true;
  $("onboarding").hidden = all.length > 0;
  $("no-match").hidden = !all.length || visible.length > 0;
  $("services").hidden = !visible.length;
  $("services").tBodies[0].replaceChildren(...visible.map(service => serviceRow(service, query)));
}

async function refresh(manual = false) {
  const request = ++revision;
  try {
    const data = await api("state");
    if (request !== revision) return;
    const changed = JSON.stringify(data) !== JSON.stringify(state);
    state = data;
    $("admin-scope").textContent = state.allowRemoteAdmin ? "远程管理已开启" : "仅限本机管理";
    const entry = routeUrl("/");
    $("listen").textContent = entry ? new URL(entry).origin : "仅服务器本机可访问";
    $("listen").title = "网关监听 " + state.listen;
    $("all-addresses").hidden = new URL(state.listen).hostname !== "0.0.0.0";
    $("copy-listen").hidden = $("dashboard").hidden = !entry;
    if (entry) $("dashboard").href = routeUrl("/_wnginx");
    $("diagram-port").textContent = ":" + (new URL(state.listen).port || "80");
    $("task").setAttribute("aria-checked", String(state.loginTask));
    $("connection").textContent = "已连接";
    $("connection").className = "live";
    for (const id of ["create", "mount", "upload-package", "copy-listen", "task", "open-notice", "open-news"]) $(id).disabled = false;
    message("error");
    if (changed) render();
    if (manual) toast("服务状态已刷新");
  } catch (error) {
    if (request !== revision) return;
    $("connection").textContent = "连接中断";
    $("connection").className = "offline";
    if (!state) $("loading").textContent = "暂时无法读取服务，请刷新重试。";
    message("error", "无法刷新服务状态。" + error.message);
  }
}

async function mutate(path, body, feedback, dialog) {
  if (busy) return;
  busy = true;
  ++revision;
  const pane = dialog || document.querySelector("main");
  message("operation-error");
  pane.inert = true;
  try {
    const result = await api(path, body);
    dialog?.close();
    if (dialog === $("editor")) clearFilter();
    await refresh();
    if (typeof feedback === "function") feedback(result);
    else toast(feedback);
  } catch (error) {
    await refresh();
    // Creation can persist even if the process failed to start. Keep the saved
    // row in view so the next action edits or starts it instead of duplicating it.
    if (dialog === $("editor") && error.saved) {
      dialog.close();
      clearFilter();
    }
    if (dialog?.open) {
      const id = dialog === $("editor") ? "form-error" : dialog.querySelector('[role="alert"]').id;
      message(id, error.message);
      $(id).scrollIntoView({ block: "center" });
    } else message("operation-error", error.message);
  } finally {
    pane.inert = false;
    busy = false;
  }
}

function clearFilter() {
  filter = "all";
  $("search").value = "";
  render();
}
function confirmChange(title, text, caption, action, destructive = false) {
  $("confirm-title").textContent = title;
  $("confirm-text").textContent = text;
  $("accept").textContent = caption;
  $("accept").className = destructive ? "danger" : "primary";
  $("accept").onclick = action;
  message("confirm-error");
  $("confirm").showModal();
}

function showSection(id) {
  for (const tab of document.querySelectorAll("#config .tabs button")) {
    const panel = $(tab.getAttribute("aria-controls"));
    panel.hidden = panel.id !== id;
    tab.setAttribute("aria-pressed", String(!panel.hidden));
  }
  document.querySelector(".editor-content").scrollTop = 0;
  if (id === "card") {
    if (!$("presets").childElementCount) createPresets();
    // Choose just once for a new preview. Edits and changes of runtime keep it.
    if (!illustration) illustration = randomIllustration();
    renderCard();
  }
}

const tagInput = $("tag-input");
let selectedTags = [], suggestedTags = [], composingTag = false;
const tagSeparator = /[,，\r\n]/;
function uniqueTags(values) {
  const byName = new Map();
  for (const value of values) {
    const tag = value.trim();
    const key = tag.toLowerCase();
    if (tag && !byName.has(key)) byName.set(key, tag);
  }
  return [...byName.values()];
}

function renderSuggestions() {
  const query = tagInput.value.trim().toLowerCase();
  const used = new Set(selectedTags.map(tag => tag.toLowerCase()));
  const options = suggestedTags.filter(tag => !used.has(tag.toLowerCase()) &&
    tag.toLowerCase().includes(query)).slice(0, 6);
  const group = $("tag-suggestions");
  group.hidden = !options.length || selectedTags.length >= 24;
  group.replaceChildren(element("span", "", "已有标签"));
  for (const tag of options) {
    const choice = element("button", "truncate", tag);
    choice.type = "button";
    choice.title = tag;
    choice.onclick = () => {
      tagInput.value = tag;
      commitTags();
      tagInput.focus();
    };
    group.append(choice);
  }
}

function renderTags() {
  $("tag-count").textContent = selectedTags.length + " / 24";
  $("tag-chips").replaceChildren();
  for (const [index, tag] of selectedTags.entries()) {
    const chip = element("button", "tag-chip");
    chip.type = "button";
    chip.setAttribute("aria-label", "移除标签 " + tag);
    chip.title = "移除标签 " + tag;
    chip.append(element("span", "truncate", tag), icon("close"));
    chip.onclick = () => {
      selectedTags.splice(index, 1);
      message("tag-error");
      renderTags();
      tagInput.focus();
    };
    $("tag-chips").append(chip);
  }
  renderTagSummary($("sample-tags"), selectedTags);
  renderSuggestions();
}

function commitTags() {
  const next = uniqueTags([...selectedTags, ...tagInput.value.split(tagSeparator)]);
  let error = "";
  if (next.length > 24) error = "每项服务最多可添加 24 个标签。";
  else if (next.some(tag => tag.length > 32)) error = "每个标签最多 32 个字符，请缩短后重试。";
  else if (next.some(tag => /\p{Cc}/u.test(tag))) error = "标签中不能包含控制字符。";
  message("tag-error", error);
  if (error) {
    if ($("card").hidden) showSection("card");
    tagInput.focus();
    $("tag-error").scrollIntoView({block: "nearest"});
    return false;
  }
  selectedTags = next;
  tagInput.value = "";
  renderTags();
  return true;
}

function tagChanged() {
  message("tag-error");
  if (tagSeparator.test(tagInput.value)) commitTags();
  else renderSuggestions();
}
tagInput.oncompositionstart = () => { composingTag = true; };
tagInput.oncompositionend = () => { composingTag = false; tagChanged(); };
tagInput.oninput = event => {
  if (!composingTag && !event.isComposing) tagChanged();
};
tagInput.onkeydown = event => {
  // Enter and punctuation can accept an IME candidate without finishing a tag.
  if (composingTag || event.isComposing || event.keyCode === 229) return;
  if (event.key === "Enter" || tagSeparator.test(event.key)) {
    event.preventDefault();
    commitTags();
  }
};
tagInput.onpaste = event => {
  const text = event.clipboardData?.getData("text/plain");
  if (!text || !tagSeparator.test(text)) return;
  // A single-line input would otherwise silently remove line separators.
  event.preventDefault();
  tagInput.setRangeText(text.replace(/\r\n?|\n/g, ","), tagInput.selectionStart, tagInput.selectionEnd, "end");
  commitTags();
};
$("tag-add").onclick = () => { commitTags(); tagInput.focus(); };

// Keep each draft name while switching transports or temporarily changing the route.
const identityDefaults = { query: "userName", header: "X-User-Name" };
let preferredTransport, identityNames;
$("identity-transport").oninput = event => { preferredTransport = event.target.value; };
$("identity-param").oninput = event => { identityNames[$("identity-transport").value] = event.target.value; };

function updateIdentityOptions(files, direct, prefix) {
  $("identity-options").hidden = $("identity-options").disabled = !$("require-identity").checked;
  const transport = files || direct ? "query" : preferredTransport;
  const header = transport === "header";
  $("identity-header").disabled = files || direct;
  $("identity-limit").hidden = !files && !direct;
  $("identity-transport").value = transport;
  $("identity-param-label").textContent = header ? "请求头名称" : "查询参数名";
  $("identity-param").placeholder = identityDefaults[transport];
  $("identity-param").value = identityNames[transport];
  const path = prefix + (!prefix || files || direct || $("slash").checked ? "/" : "");
  const name = identityNames[transport] || identityDefaults[transport];
  const encoded = $("identity-encoding").value === "base64";
  const value = encoded ? btoa("alice") : "alice";
  $("identity-example").textContent = header ? name + ": " + value : path + "?" + new URLSearchParams([[name, value]]);
  $("identity-help").textContent = !header
    ? "用户名可能出现在浏览器历史记录和服务日志中。Base64 不提供加密保护。"
    : encoded ? "请在后端将请求头的值用 Base64 解码，再按 UTF-8 读取用户名。"
    : "明文用户名按 UTF-8 传递。如果后端只支持 ASCII 请求头，请选择 Base64。";
}

let source, packageRoot, inspection, checkedFile, imageBusy, manifest, restoreDraft;
const sourceDrafts = new Map();
const zipFile = $("zip-file");
const zipMax = 50 * 1024 * 1024;

function resetInspection() {
  inspection?.abort();
  restoreDraft?.();
  inspection = checkedFile = manifest = null;
  $("zip-manifest").checked = false;
  $("zip-manifest-label").hidden = true;
  $("zip-full").checked = $("zip-overwrite").checked = false;
  message("zip-status");
  message("zip-error");
}

function clearZip() {
  resetInspection();
  zipFile.value = "";
}

function setSource(mode) {
  if (source === mode) return;
  if (manifest) clearZip();
  if (source) {
    const fields = ["kind", "entry", "port", "cwd", "args", "env"];
    sourceDrafts.set(source, Object.fromEntries(fields.map(id => [id, $(id).value])));
    const draft = sourceDrafts.get(mode) ?? {
      kind: mode === "static" ? "static" : "node", entry: "", port: "", cwd: "", args: "", env: ""
    };
    for (const [id, value] of Object.entries(draft)) $(id).value = value;
  }
  showSource(mode);
  if (mode !== "local" && zipFile.files.length) inspectZip();
  else { clearZip(); updateEditor(); }
}

function showSource(mode) {
  source = mode;
  message("form-error");
  $("editor-title").textContent = editing.id ? "编辑服务" : mode !== "local" ? "上传 ZIP 创建网站"
    : $("kind").value === "static" ? "挂载静态目录" : "新建服务";
  $("source").hidden = !!editing.id;
  for (const item of $("source").children) item.setAttribute("aria-pressed", String(item.value === mode));
  $("package").hidden = mode === "local";
  for (const option of $("kind").options) option.hidden = option.disabled = mode === "dynamic" && !managed(option.value);
  $("zip-help").textContent = "最大 50 MiB。" + (mode === "static"
    ? "根目录须包含 index.html 或 index.htm。"
    : "仅上传可信程序。默认数据目录为包根目录下的 data。") +
    (editing.id ? "更新包可选。" : "根目录有 wnginx.deploy.xml 时自动填写配置。");
  $("zip-overwrite-label").hidden = mode !== "dynamic";
}
for (const item of $("source").children) item.onclick = () => setSource(item.value);
$("zip-choose").onclick = () => zipFile.click();
$("zip-clear").onclick = () => { clearZip(); updateEditor(); };

// Snapshot the raw controls before applying a manifest. The draft may contain
// incomplete paths, unfinished tags or invalid KEY=value lines, so do not parse it.
function applyManifest() {
  const previous = { source, editing, initialArgs, initialEnv, preferredTransport, identityNames,
    selectedTags, iconImage, illustration };
  const fields = [...$("config").querySelectorAll("input:not([type=file]), select, textarea")]
    .filter(field => !field.closest("#package"))
    .map(field => {
      const key = field.type === "checkbox" ? "checked" : "value";
      return [field, key, field[key]];
    });
  restoreDraft = () => {
    restoreDraft = null;
    ({ editing, initialArgs, initialEnv, preferredTransport, identityNames,
      selectedTags, iconImage, illustration } = previous);
    showSource(previous.source);
    for (const [field, key, value] of fields) field[key] = value;
    renderTags();
    message("tag-error");
    message("upload-status");
  };
  showSource(manifest.kind === "static" ? "static" : "dynamic");
  fillEditor({ ...manifest, id: editing.id });
}

$("zip-manifest").onchange = event => {
  if (event.target.checked) applyManifest();
  else restoreDraft();
  updateEditor();
};

zipFile.onchange = inspectZip;
async function inspectZip() {
  const file = zipFile.files[0];
  resetInspection();
  if (!file) return updateEditor();
  const job = inspection = new AbortController();
  message("zip-status", "正在上传并校验 ZIP…");
  updateEditor();
  try {
    if (!/\.zip$/i.test(file.name) || file.size > zipMax)
      throw new Error("请选择不超过 50 MiB 的 .zip 文件。");
    const body = new FormData();
    body.append("file", file);
    const info = await api("packages/inspect?kind=" + source, body, job.signal);
    if (job !== inspection) return;
    let hint = editing.id ? "校验通过。沿用当前配置，可手动调整。" : info.hint || "校验通过。";
    if (info.manifest) {
      if (editing.id && (info.manifest.kind === "static") !== (source === "static"))
        throw new Error("wnginx.deploy.xml 的网站类型与当前网站不一致，不能在静态和动态网站之间切换。");
      manifest = info.manifest;
      if (editing.id) {
        if (info.autoPort) manifest.port = editing.port;
        $("zip-manifest-label").hidden = false;
        hint = "已识别 wnginx.deploy.xml。默认沿用当前配置，勾选后将替换全部设置，包括访问权限和环境变量。" +
          (info.autoPort ? "清单未指定端口，将沿用原端口。" : "");
      } else applyManifest();
    } else if (!editing.id) {
      const name = file.name.slice(0, -4);
      if (!$("name").value) $("name").value = name.slice(0, 100);
      if (!$("prefix").value && /^[a-zA-Z0-9_-]{1,255}$/.test(name) && name !== "_wnginx") $("prefix").value = "/" + name;
      if (source === "dynamic") {
        $("kind").value = info.kind;
        $("entry").value = info.entry;
        $("cwd").value = info.workingDirectory;
        $("args").value = info.arguments.join("\n");
        $("env").value = Object.entries(info.environment).map(([k, v]) => k + "=" + v).join("\n");
        $("port").value = info.port || "";
      }
    }
    checkedFile = file;
    message("zip-status", hint);
  } catch (error) {
    if (job !== inspection) return;
    message("zip-status");
    message("zip-error", file.name + " · " + error.message);
  } finally {
    if (job === inspection) {
      inspection = null;
      updateEditor();
    }
  }
}

function updateSaveButton() {
  const requiresZip = source !== "local" && (!editing.id || zipFile.files.length > 0);
  $("save").disabled = imageBusy || !!inspection || (requiresZip && !checkedFile);
}

function updatePackage() {
  const file = zipFile.files[0];
  $("zip-caption").textContent = file ? "更换 ZIP" : editing.id ? "更新 ZIP" : "选择 ZIP";
  $("zip-name").textContent = $("zip-name").title = file ? file.name : packageRoot || "尚未选择文件";
  $("zip-clear").hidden = !file;
  $("zip-options").hidden = !editing.id || !checkedFile;
  const full = $("zip-full").checked;
  const overwrite = $("zip-overwrite").checked;
  $("zip-policy").textContent = (full ? "全量更新将移除旧目录。" : "增量更新仅新增和替换同名文件。") +
    (source !== "dynamic" ? "" : !overwrite ? "保留原有 data 目录。" :
      full ? "原有 data 目录也将被移除。" : "同名数据文件会被替换。") + "更新前自动备份。";
  $("zip-policy").classList.toggle("warning", full || overwrite);
  updateSaveButton();
}

function openEditor(config = {}, kind = "node", mode = "local") {
  packageRoot = state.services.find(item => item.config.id === config.id)?.packageRoot || "";
  if (packageRoot) mode = config.kind === "static" ? "static" : "dynamic";
  const relative = path => packageRoot && path ? path.slice(packageRoot.length + 1).replaceAll("\\", "/") : path || "";
  fillEditor({ ...config, kind: config.kind || kind,
    entry: relative(config.entry), workingDirectory: relative(config.workingDirectory) });
  setSource(mode);
  $("editor").showModal();
  $("editor").scrollTop = 0;
}

function fillEditor(config) {
  editing = config;
  $("kind").value = config.kind;
  $("name").value = config.name || "";
  $("entry").value = config.entry;
  $("port").value = config.port || "";
  $("prefix").value = config.prefix || "";
  $("cwd").value = config.workingDirectory;
  $("args").value = (config.arguments || []).join("\n");
  $("env").value = Object.entries(config.environment || {}).map(([k, v]) => k + "=" + v).join("\n");
  initialArgs = $("args").value;
  initialEnv = $("env").value;
  $("autostart").checked = config.autoStart ?? true;
  $("route-mode").value = config.routeMode || "path";
  $("strip").checked = config.stripPrefix ?? true;
  $("slash").checked = config.redirectSlash ?? true;
  $("rewrite").checked = config.rewriteLocation ?? true;
  $("spa").checked = config.spa ?? false;
  $("directory-browsing").checked = config.directoryBrowsing ?? false;
  $("require-identity").checked = config.requireIdentity ?? false;
  preferredTransport = config.identityTransport || "query";
  identityNames = { ...identityDefaults };
  if (config.identityParam) identityNames[preferredTransport] = config.identityParam;
  $("identity-encoding").value = config.identityEncoding || "plain";
  $("card-title").value = config.cardTitle || "";
  $("card-description").value = config.cardDescription || "";
  selectedTags = uniqueTags(config.tags || []);
  suggestedTags = uniqueTags(state.services.flatMap(item => item.config.tags || []));
  tagInput.value = "";
  composingTag = false;
  message("tag-error");
  renderTags();
  iconImage = isImage(config.cardIcon) ? config.cardIcon : "";
  $("icon-text").value = iconImage ? "" : config.cardIcon || "";
  illustration = config.cardIllustration || "";
  showSection("routing");
  message("form-error");
  message("upload-status");
}
function updateEditor() {
  const kind = $("kind").value;
  const files = kind === "static";
  const direct = !files && $("route-mode").value === "redirect";
  const packaged = source !== "local";
  const detecting = !!inspection && !editing.id;
  updatePackage();
  $("kind").disabled = source === "static" || detecting;
  $("args").disabled = $("env").disabled = $("cwd").disabled = detecting;
  $("entry-label").hidden = kind === "proxy" || source === "static";
  $("entry").disabled = detecting || $("entry-label").hidden;
  $("entry-title").textContent = (files ? "静态目录" : kind === "exe" ? "可执行文件" : "入口脚本") +
    (packaged ? "（相对于包根目录）" : "");
  const entry = { static: "", exe: "app.exe", python: "main.py" }[kind] ?? "server.js";
  $("entry").placeholder = packaged ? entry : "D:\\sites\\portal" + (entry ? "\\" + entry : "");
  $("cwd-title").textContent = packaged ? "工作目录（相对于包根目录）" : "工作目录";
  $("cwd").placeholder = packaged ? "留空使用包根目录" : "默认使用入口文件所在目录，例如 D:\\sites\\portal";
  $("port-label").hidden = files;
  $("port").disabled = detecting || files;
  $("route-label").hidden = files;
  $("strip-label").hidden = $("rewrite-label").hidden = files || direct;
  $("spa-label").hidden = $("directory-browsing-label").hidden = !files;
  $("launch-tab").hidden = !managed(kind);
  $("restart-note").hidden = !state.services.some(item => item.config.id === editing.id && managed(item.config.kind) && running(item));
  $("restart-note").textContent = checkedFile ? "更新时将停止进程，完成后自动重启。" : "更改启动配置会重启进程，单独修改卡片不会重启。";
  $("save").textContent = inspection ? "正在校验…" : checkedFile || (packaged && !editing.id) ?
    (editing.id ? "更新网站" : $("autostart").checked ? "部署并启动" : "部署网站") : editing.id ? "保存更改" : !$("autostart").checked ? "保存" :
    files ? "挂载目录" : kind === "proxy" ? "保存并启用" : "保存并启动";
  const prefix = ($("prefix").value.trim() || (files ? "/docs" : "/node1")).replace(/\/+$/, "");
  const port = $("port").value || "8888";
  const host = direct ? new URL(state.listen).hostname : "127.0.0.1";
  $("slash-label").hidden = files || direct || !prefix;
  updateIdentityOptions(files, direct, prefix);
  $("args").placeholder = "--port\n" + port;
  $("env").placeholder = ({ python: "PYTHONUTF8=1", node: "NODE_ENV=production", bun: "NODE_ENV=production" }[kind] || "APP_ENV=production") + "\nLOG_LEVEL=info";
  $("default-env").textContent = "HOST=" + host + "\nPORT=" + port + "\nWNGINX_PREFIX=" + (direct ? "/" : prefix || "/") +
    (source === "dynamic" ? "\nWNGINX_DATA_DIR=" + (packageRoot || "<包根目录>") + "\\data" : "");
  const example = prefix + "/api/user";
  const browsing = files && $("directory-browsing").checked;
  $("example").textContent = files ? prefix + "/ → index.html 或 index.htm" + (browsing ? " 或目录列表" : "")
    : direct ? example + " → http://" + new URL(routeUrl("/") ?? state.listen).hostname + ":" + port + "/api/user"
    : example + " → 127.0.0.1:" + port + ($("strip").checked ? "/api/user" : example);
  $("base-note").textContent = direct
    ? "浏览器将通过当前网关的 IP 直连后端端口，移除前缀并保留请求方法。请确认后端监听地址、防火墙和访问权限允许直连。"
    : browsing ? "访问者可以浏览没有首页的目录。请确认文件名和文件内容都可以公开。"
    : !prefix ? "根路径会接收未匹配到其他服务的请求。应用中心仍可通过 /_wnginx/ 访问。"
    : "请将网站的资源和路由基路径设为 " + prefix + "/。" +
      (files ? "仅挂载可公开访问的构建目录。" : "应用需自行设置 Cookie Path。");
  $("example").parentElement.classList.toggle("notice", direct || browsing);
  if (!$("card").hidden) renderCard();
}

function readConfig() {
  const kind = $("kind").value;
  const files = kind === "static";
  const direct = !files && $("route-mode").value === "redirect";
  const requireIdentity = $("require-identity").checked;
  const savedTransport = editing.identityTransport || "query";
  const identityTransport = requireIdentity ? $("identity-transport").value : files || direct ? "query" : savedTransport;
  const savedParam = identityTransport === savedTransport ? editing.identityParam : null;
  const prefix = $("prefix").value.trim();
  if ((prefix === "/" && editing.prefix !== "/") || /^\/_wnginx(?:\/|$)/.test(prefix)) {
    showSection("routing");
    throw new Error("根路径 / 和 /_wnginx 已由应用中心保留，请为服务选择其他路径。");
  }
  if (!/^\/(?:[a-zA-Z0-9_-]+(?:\/[a-zA-Z0-9_-]+)*)?$/.test(prefix)) {
    showSection("routing");
    throw new Error("路径段仅限英文字母、数字、下划线和连字符。请以 / 开头，非根路径末尾不加斜杠。");
  }
  // Preserve externally configured values that a line-based text area cannot
  // round-trip, e.g. a multiline environment variable or one empty argument.
  const keepEnv = managed(kind) && editing.environment && $("env").value === initialEnv;
  const environment = keepEnv ? editing.environment : Object.create(null);
  const keys = new Set();
  if (managed(kind) && !keepEnv) for (const line of $("env").value.split("\n")) {
    if (!line.trim()) continue;
    const split = line.indexOf("=");
    const key = line.slice(0, split).trim();
    if (split < 1 || !key || keys.has(key.toUpperCase())) {
      showSection("launch");
      throw new Error(split < 1 || !key ? "请按照 KEY=value 的格式填写环境变量。" : "重复的环境变量：" + key);
    }
    keys.add(key.toUpperCase());
    environment[key] = line.slice(split + 1);
  }
  return {
    id: editing.id || "", name: $("name").value.trim(), kind,
    entry: kind === "proxy" ? "" : $("entry").value.trim(),
    workingDirectory: managed(kind) ? $("cwd").value.trim() : "",
    arguments: !managed(kind) ? [] : editing.arguments && $("args").value === initialArgs
      ? editing.arguments : $("args").value ? $("args").value.split("\n") : [],
    environment, port: files ? 0 : Number($("port").value),
    autoStart: $("autostart").checked, prefix, stripPrefix: files || direct || $("strip").checked,
    routeMode: direct ? "redirect" : "path", redirectSlash: files || (!direct && $("slash").checked),
    rewriteLocation: !files && !direct && $("rewrite").checked, spa: files && $("spa").checked,
    directoryBrowsing: files && $("directory-browsing").checked,
    requireIdentity, identityTransport,
    identityParam: requireIdentity ? $("identity-param").value : savedParam || identityDefaults[identityTransport],
    identityEncoding: requireIdentity ? $("identity-encoding").value : editing.identityEncoding || "plain",
    cardTitle: $("card-title").value.trim(), cardDescription: $("card-description").value.trim(),
    tags: selectedTags,
    cardIcon: iconImage || $("icon-text").value.trim(), cardIllustration: illustration
  };
}

// Only insert validated, local image sources in the open editor. The table
// remains lightweight even if each service has an uploaded illustration.
const defaultSymbol = { node: "summit", bun: "orbit", python: "wave", exe: "grid", static: "forest", proxy: "dunes" };
const isImage = value => typeof value === "string" && (
  /^data:image\/(?:png|jpeg|webp);base64,/.test(value) ||
  /^\/_wnginx\/image\/[a-f0-9]{64}\.(?:png|jpg|webp)$/.test(value)
);
const artUrl = key => "/_wnginx/art/" + key + ".svg";
let iconImage = "", illustration = "", uploadId = 0;
$("card").addEventListener("error", event => {
  if (event.target.getAttribute("src")?.startsWith("/_wnginx/image/")) {
    message("upload-status", "无法加载已保存的图片，请检查数据目录中的 card-images 文件夹或重新上传。");
  }
}, true);

function randomIllustration() {
  const usage = new Map(Object.keys(state.illustrations).filter(key => key !== illustration).map(key => [key, 0]));
  for (const {config} of state.services) {
    const key = config.cardIllustration;
    if (config.id !== editing.id && usage.has(key)) usage.set(key, usage.get(key) + 1);
  }
  const min = Math.min(...usage.values());
  const pool = [...usage.keys()].filter(key => usage.get(key) === min);
  return pool[Math.floor(Math.random() * pool.length)];
}
function renderCard() {
  const kind = $("kind").value;
  const src = isImage(illustration) ? illustration : artUrl(illustration);
  if ($("sample-art").getAttribute("src") !== src) $("sample-art").src = src;
  const title = $("card-title").value.trim() || $("name").value.trim() || "应用名称";
  $("sample-title").textContent = title;
  $("sample-description").textContent = $("card-description").value.trim() || $("prefix").value.trim() || "应用说明";
  $("icon-text").disabled = !!iconImage;
  $("icon-text").placeholder = iconImage ? "已使用上传图片" : "表情、简短文字或默认图标";
  $("icon-choose").textContent = iconImage ? "更换图标" : "上传图标";
  $("art-choose").textContent = isImage(illustration) ? "更换插图" : "上传插图";
  $("art-label").textContent = "卡片插图";
  const glyph = $("sample-icon");
  const text = $("icon-text").value.trim();
  glyph.classList.toggle("initials", !iconImage && [...text].length > 2 && !/\p{Extended_Pictographic}/u.test(text));
  glyph.dataset.symbol = iconImage || text ? "" : defaultSymbol[kind];
  if (iconImage) {
    if (glyph.firstChild?.getAttribute?.("src") !== iconImage) {
      const img = element("img");
      img.src = iconImage;
      img.alt = "";
      glyph.replaceChildren(img);
    }
  } else if (text) glyph.textContent = text;
  else glyph.replaceChildren(icon(defaultSymbol[kind]));
  for (const preset of $("presets").children) {
    preset.setAttribute("aria-pressed", String(preset.value === illustration));
  }
}
function createPresets() {
  for (const [key, label] of Object.entries(state.illustrations)) {
    const preset = element("button");
    preset.type = "button";
    preset.value = key;
    const img = element("img");
    img.loading = "lazy";
    img.alt = "";
    img.src = artUrl(key);
    preset.append(img, label);
    preset.onclick = () => {
      illustration = key;
      message("upload-status");
      renderCard();
    };
    $("presets").append(preset);
  }
}

async function resizeImage(file, asIcon) {
  if (!["image/png", "image/webp", "image/jpeg"].includes(file.type))
    throw new Error("请选择 PNG、JPEG 或 WebP 格式的本地图片。");
  const bitmap = await createImageBitmap(file).catch(() => null);
  if (!bitmap) throw new Error("无法读取图片，请检查文件格式。");
  const limit = (asIcon ? 96 : 384) * 1024;
  const canvas = document.createElement("canvas");
  const context = canvas.getContext("2d");
  try {
    // Preserve the icon's aspect ratio. The public card uses a 3:1 cover.
    const w = asIcon ? bitmap.width : Math.min(bitmap.width, bitmap.height * 3);
    const h = asIcon ? bitmap.height : w / 3;
    let scale = Math.min(1, (asIcon ? 240 : 1440) / Math.max(w, h));
    for (let attempt = 0; attempt < 6; ++attempt) {
      canvas.width = Math.max(1, Math.round(w * scale));
      canvas.height = Math.max(1, Math.round(h * scale));
      context.imageSmoothingQuality = "high";
      context.drawImage(bitmap, (bitmap.width - w) / 2, (bitmap.height - h) / 2, w, h,
        0, 0, canvas.width, canvas.height);
      const blob = await new Promise(resolve => canvas.toBlob(resolve, "image/webp", 0.9));
      if (!blob) break;
      if (blob.size <= limit) {
        return await new Promise((resolve, reject) => {
          const reader = new FileReader();
          reader.onload = () => resolve(reader.result);
          reader.onerror = () => reject(new Error("读取图片失败。"));
          reader.readAsDataURL(blob);
        });
      }
      scale *= 0.75;
    }
    throw new Error("图片处理失败，请尝试更小的图片。");
  } finally {
    bitmap.close();
  }
}

function lockImages(locked) {
  imageBusy = locked;
  updateSaveButton();
  for (const control of document.querySelectorAll("#card .asset-row button")) control.disabled = locked;
}
for (const part of ["icon", "art"]) {
  const fileInput = $(part + "-file");
  $(part + "-choose").onclick = () => fileInput.click();
  $(part + "-reset").onclick = () => {
    if (part === "icon") iconImage = $("icon-text").value = "";
    else illustration = randomIllustration();
    message("upload-status");
    renderCard();
  };
  fileInput.onchange = async () => {
    const file = fileInput.files[0];
    if (!file) return;
    fileInput.value = "";
    const id = ++uploadId;
    lockImages(true);
    message("upload-status", "正在本机处理图片…");
    try {
      const image = await resizeImage(file, part === "icon");
      if (id !== uploadId) return;
      if (part === "icon") {
        iconImage = image;
        $("icon-text").value = "";
      } else illustration = image;
      message("upload-status", "已生成预览，保存后生效。");
      renderCard();
    } catch (error) {
      if (id === uploadId) message("upload-status", error.message);
    } finally {
      if (id === uploadId) lockImages(false);
    }
  };
}
$("editor").onclose = () => {
  ++uploadId;
  clearZip();
  lockImages(false);
  sourceDrafts.clear();
  source = packageRoot = null;
  $("sample-art").removeAttribute("src");
  $("sample-icon").replaceChildren();
  iconImage = illustration = "";
  initialArgs = initialEnv = "";
  $("config").reset();
  editing = null;
};
for (const tab of document.querySelectorAll("#config .tabs button")) {
  tab.onclick = () => showSection(tab.getAttribute("aria-controls"));
}
// Native validation cannot focus a required field while its section is hidden.
$("config").addEventListener("invalid", event => {
  const section = event.target.closest("section");
  if (section?.hidden) showSection(section.id);
}, true);

let logService, logRevision = 0;
function viewLogs(config) {
  logService = config;
  $("log-title").textContent = config.name + " · 日志";
  $("output").textContent = "正在读取日志…";
  $("log-view").showModal();
  refreshLogs();
}
async function refreshLogs() {
  const request = ++logRevision;
  const output = $("output");
  try {
    const data = await api("services/" + encodeURIComponent(logService.id) + "/logs");
    if (request !== logRevision || !$("log-view").open) return;
    const atEnd = output.scrollHeight - output.scrollTop - output.clientHeight < 30;
    const text = data.lines.join("\n") || "暂无日志";
    if (output.textContent !== text) output.textContent = text;
    if (atEnd) output.scrollTop = output.scrollHeight;
  } catch (error) {
    if (request === logRevision) output.textContent = "读取日志失败。" + error.message;
  }
}

$("create").onclick = () => openEditor();
$("mount").onclick = () => openEditor({}, "static");
$("upload-package").onclick = () => openEditor({}, "static", "static");
$("package-dismiss").onclick = () => { $("package-result").hidden = true; };
$("copy-listen").onclick = () => copy(routeUrl("/"));
$("refresh").onclick = () => {
  message("operation-error");
  refresh(true);
  loadUpdate();
};
$("reset").onclick = clearFilter;
$("search").oninput = render;
for (const item of $("filters").children) item.onclick = () => {
  filter = item.dataset.filter;
  render();
};
for (const close of document.querySelectorAll("[data-close]")) close.onclick = () => close.closest("dialog").close();
for (const dialog of document.querySelectorAll("dialog")) dialog.oncancel = event => {
  if (busy) event.preventDefault();
};
$("task").onclick = () => {
  const enabled = !state.loginTask;
  confirmChange(enabled ? "启用登录启动？" : "关闭登录启动？",
    enabled ? "将为当前 Windows 用户注册计划任务。下次登录时，Wnginx 会启动所有勾选自动启动的服务。"
      : "将移除当前用户的 Wnginx 计划任务。正在运行的服务不受影响。",
    enabled ? "启用" : "关闭", () => mutate("login-task", { enabled }, enabled ? "已启用登录启动" : "已关闭登录启动", $("confirm")));
};

const updateDialog = $("update-dialog");
const updateFile = $("update-file");
const updateUser = $("update-user"), updatePassword = $("update-password");
let updateInspection;

async function loadUpdate() {
  $("upload-update").disabled = true;
  try {
    const { version, available, reason, last } = await api("update");
    $("update-version").textContent = "v" + version;
    $("update-help").textContent = reason || "请上传可信来源的 Windows x64 发布包（ZIP），升级前需验证 LDAP 账号。";
    $("update-result").classList.toggle("warning", ["failed", "rolledBack"].includes(last?.state));
    message("update-result", last?.message);
    const when = Date.parse(last?.time);
    message("update-operator", [last?.operator && "操作人 " + last.operator, last?.clientIp,
      Number.isFinite(when) && panelDate.format(when)].filter(Boolean).join(" · "));
    if (last?.state === "pending") {
      // A reload during the restart can recover the job from the server.
      if (!busy && !document.querySelector("dialog[open]")) trackUpdate(last.id, false);
      return;
    }
    $("upload-update").disabled = !available;
  } catch {
    $("update-help").textContent = "暂时无法检查升级程序，请刷新重试。";
  }
}

$("upload-update").onclick = () => updateFile.click();
updateDialog.onclose = () => {
  updateUser.value = updatePassword.value = "";
  updateInspection?.abort();
  updateInspection = null;
  $("update-apply").onclick = null;
};
updateFile.onchange = async () => {
  const file = updateFile.files[0];
  updateFile.value = "";
  if (!file) return;
  const request = updateInspection = new AbortController();
  $("update-name").textContent = file.name;
  $("update-size").textContent = (file.size / 1048576).toFixed(2) + " MiB";
  $("update-package").hidden = $("update-warning").hidden = $("update-apply").hidden = false;
  $("update-auth").hidden = true;
  $("update-apply").disabled = true;
  $("update-cancel").textContent = "取消";
  message("update-versions");
  message("update-error");
  message("update-status", "正在上传并校验升级包…");
  $("update-progress").hidden = false;
  updateDialog.showModal();
  try {
    if (!/\.zip$/i.test(file.name) || file.size > zipMax)
      throw new Error("请选择不超过 50 MiB 的 .zip 文件。");
    const body = new FormData();
    body.append("file", file);
    const { id, version, size } = await api("update/inspect", body, request.signal);
    if (request.signal.aborted) return;
    if (!id || !version || size !== file.size) throw new Error("升级包信息不完整，请重新上传。");
    message("update-versions", "当前版本 " + $("update-version").textContent + "  →  目标版本 v" + version);
    message("update-status", "升级包已通过预检。");
    $("update-auth").hidden = false;
    $("update-apply").onclick = () => verifyUpdate(id);
    $("update-apply").disabled = false;
    updateUser.focus();
  } catch (error) {
    if (request.signal.aborted) return;
    message("update-status");
    message("update-error", error.message);
  } finally {
    if (!request.signal.aborted) $("update-progress").hidden = true;
  }
};

async function verifyUpdate(id) {
  if (busy || !updateUser.reportValidity() || !updatePassword.reportValidity()) return;
  const name = accountName(updateUser.value);
  if (!name) {
    message("update-error", "请输入有效的 LDAP 账号。");
    updatePassword.value = "";
    return updateUser.focus();
  }
  busy = $("update-cancel").disabled = $("update-apply").disabled = true;
  $("update-auth").hidden = true;
  $("update-progress").hidden = false;
  message("update-error");
  message("update-status", "正在验证 LDAP 账号…");
  try {
    // Never reuse a challenge or retain credentials for a retry.
    const sealing = encryptCredentials(name, updatePassword.value, "/api/update/key?id=" + encodeURIComponent(id));
    updateUser.value = updatePassword.value = "";
    const { encrypted } = await sealing;
    try {
      await api("update/apply", { id, encrypted }, AbortSignal.timeout(60000));
    } catch (error) {
      // A disconnect after submitting may mean the updater already took over.
      if (error.status) throw error;
    }
  } catch (error) {
    $("update-progress").hidden = true;
    $("update-auth").hidden = false;
    message("update-status");
    message("update-error", error.loginError || (error.status ? error.message : "无法加密升级凭证，请检查连接后重试。"));
    updateUser.focus();
    return;
  } finally {
    updateUser.value = updatePassword.value = "";
    busy = $("update-cancel").disabled = $("update-apply").disabled = false;
  }
  trackUpdate(id, true);
}

async function trackUpdate(id, showPackage) {
  if (busy) return;
  busy = true;
  ++revision;
  message("error");
  message("update-error");
  $("update-actions").hidden = $("update-warning").hidden = $("update-auth").hidden = true;
  $("update-package").hidden = !showPackage;
  $("update-progress").hidden = false;
  if (!updateDialog.open) updateDialog.showModal();
  try {
    $("upload-update").disabled = true;
    $("connection").textContent = "升级中";
    $("connection").className = "";
    message("update-status", "正在等待 Wnginx 重启并检查升级结果，完成后将自动刷新。");
    const deadline = Date.now() + 120000;
    while (Date.now() < deadline) {
      await new Promise(resolve => setTimeout(resolve, 1500));
      const result = await api("update", undefined, AbortSignal.timeout(3000)).catch(() => null);
      if (result?.last?.id === id && ["succeeded", "rolledBack", "failed"].includes(result.last.state)) {
        location.reload();
        return;
      }
    }
    throw new Error("等待超时，暂时无法确认升级结果。请稍后刷新管理面板，或在服务器上查看升级日志。");
  } catch (error) {
    busy = false;
    $("update-progress").hidden = $("update-apply").hidden = true;
    $("update-actions").hidden = false;
    $("update-cancel").textContent = "关闭";
    message("update-status");
    message("update-error", error.message);
    $("update-cancel").focus();
    refresh();
  }
}

$("config").oninput = event => {
  message("form-error");
  if (event.target !== tagInput) updateEditor();
};
function deployPackage(config) {
  const body = new FormData();
  const full = $("zip-full").checked;
  const overwriteData = $("zip-overwrite").checked;
  body.append("file", checkedFile);
  body.append("config", JSON.stringify({
    ...config, entry: config.entry.replaceAll("\\", "/"), workingDirectory: config.workingDirectory.replaceAll("\\", "/")
  }));
  body.append("full", String(full));
  body.append("overwriteData", String(overwriteData));
  const submit = async () => {
    $("package-result").hidden = true;
    $("save").textContent = "正在部署…";
    await mutate("packages", body, result => {
      $("package-summary").textContent = "“" + config.name + "”部署成功。新增 " + result.created +
        " 个文件，更新 " + result.updated + " 个文件，跳过 " + result.skipped + " 个文件，移除 " + result.removed + " 个文件。";
      $("package-result").hidden = false;
      $("package-result").scrollIntoView({ block: "nearest" });
    }, $("editor"));
    if ($("editor").open) updateEditor();
  };
  if (full || overwriteData) {
    confirmChange("确认更新“" + config.name + "”？", $("zip-policy").textContent, "确认更新", () => {
      $("confirm").close();
      submit();
    }, true);
  } else submit();
}
$("config").onsubmit = event => {
  event.preventDefault();
  message("form-error");
  if ($("save").disabled || composingTag || !commitTags()) return;
  try {
    const config = readConfig();
    if (checkedFile) return deployPackage(config);
    if (packageRoot) {
      const absolute = value => value ? packageRoot + "\\" + value.replaceAll("/", "\\") : packageRoot;
      config.entry = absolute(config.entry);
      if (managed(config.kind)) config.workingDirectory = absolute(config.workingDirectory);
    }
    mutate("services", config, "已保存 " + config.name, $("editor"));
  } catch (error) {
    message("form-error", error.message);
    $("form-error").scrollIntoView({ block: "center" });
  }
};
$("log-refresh").onclick = refreshLogs;

// datetime-local takes a wall clock value. Convert in the browser's time zone,
// including the applicable offset at each end of the maintenance window.
function localMinute(date) {
  return new Date(date.getTime() - date.getTimezoneOffset() * 60000).toISOString().slice(0, 16);
}

function pauseTime(value, previous) {
  // An API-created window may include seconds or a repeated hour when DST ends.
  if (previous && localMinute(new Date(previous)) === value) return previous;
  const date = new Date(value);
  return Number.isFinite(date.getTime()) && localMinute(date) === value ? date.toISOString() : null;
}

function openPause(config, path, maintenance, action) {
  const dialog = $("pause-dialog"), start = $("pause-start"), end = $("pause-end");
  const now = Date.now();
  $("pause-title").textContent = config.name + (maintenance ? " · 维护安排" : " · 暂停路由");
  $("pause-prefix").textContent = config.prefix;
  start.value = localMinute(new Date(maintenance?.start ?? now));
  end.value = localMinute(new Date(maintenance?.end ?? now + 3600000));
  $("pause-reason").value = maintenance?.reason ?? "";
  $("resume-route").hidden = !maintenance;
  $("resume-route").textContent = action;
  $("resume-route").onclick = () => mutate(path + "resume", {}, "已" + action + " · " + config.name, dialog);

  function updatePause() {
    message("pause-error");
    $("pause-submit").textContent = maintenance ? "保存更改" : new Date(start.value) > Date.now() ? "预约暂停" : "确认暂停";
  }
  updatePause();
  $("pause-form").oninput = updatePause;
  $("pause-form").onsubmit = event => {
    event.preventDefault();
    const from = pauseTime(start.value, maintenance?.start), until = pauseTime(end.value, maintenance?.end);
    const reason = $("pause-reason").value.trim();
    if (!from || !until) return message("pause-error", "请填写当前时区内有效的开始和结束时间。");
    if (Date.parse(until) <= Date.parse(from)) return message("pause-error", "结束时间必须晚于开始时间。");
    if (Date.parse(until) <= Date.now()) return message("pause-error", "结束时间必须晚于当前时间。");
    if (!reason) return message("pause-error", "请填写维护原因。");
    const body = { start: from, end: until, reason };
    const feedback = maintenance ? "已更新维护安排" : Date.parse(from) > Date.now() ? "已预约维护" : "已暂停路由";
    mutate(path + "pause", body, feedback + " · " + config.name, dialog);
  };
  dialog.showModal();
}

const keyManager = $("key-manager"), keyIssued = $("key-issued");
const panelDate = new Intl.DateTimeFormat("zh-CN", { dateStyle: "medium", timeStyle: "short" });
let keysApi;

function openApiKeys(config) {
  keysApi = "services/" + encodeURIComponent(config.id) + "/api-keys";
  $("keys-title").textContent = config.name + " · 管理 API Key";
  const direct = config.routeMode === "redirect";
  $("key-form").hidden = direct;
  $("key-policy").textContent = direct
    ? "端口直达会跳过网关，无法创建或使用 API Key。仍可撤销已有密钥。"
    : config.requireIdentity
      ? "应用程序可使用密钥以独立身份访问授权路径，无需登录应用中心。"
      : "当前服务允许匿名访问。创建密钥后仍然公开。如需限制访问，请在“编辑 → 服务与路由”中勾选“需要身份信息”。";
  $("key-policy").className = direct || !config.requireIdentity ? "preview notice" : "";
  const prefix = config.prefix === "/" ? "" : config.prefix;
  $("key-path").value = prefix + (/\/api$/i.test(prefix) ? "/*" : "/api/*");
  $("key-note").value = "";
  keyManager.showModal();
  loadApiKeys();
}

function apiKeyRow({ id, maskedKey, pathPattern, note, createdAt }) {
  const row = element("li", "flex");
  const info = element("div", "grow");
  info.append(element("strong", "", note || "未填写备注"), element("code", "", pathPattern),
    element("code", "key-mask", maskedKey), element("small", "", panelDate.format(new Date(createdAt)) + " 创建"));
  const revoke = element("button", "", "撤销");
  revoke.setAttribute("aria-label", "撤销 " + maskedKey);
  revoke.onclick = () => confirmChange("撤销 API Key？",
    (note ? "“" + note + "”的密钥 " : "密钥 ") + maskedKey + " 将立即失效，无法恢复。",
    "撤销", async () => {
      const result = await dialogRequest($("confirm"), () => api(keysApi + "/" + encodeURIComponent(id) + "/revoke", {}));
      if (!result) return;
      $("confirm").close();
      loadApiKeys("已撤销 " + maskedKey);
    }, true);
  row.append(info, revoke);
  return row;
}

async function loadApiKeys(feedback = "") {
  const list = $("keys-list");
  list.hidden = true;
  list.replaceChildren();
  $("keys-count").textContent = "已颁发的密钥";
  message("keys-status", "正在读取…");
  const keys = await dialogRequest(keyManager, () => api(keysApi));
  message("keys-status", feedback || (keys?.length === 0 ? "暂无密钥。" : ""));
  if (!keys?.length) return;
  $("keys-count").textContent += " · " + keys.length;
  list.replaceChildren(...keys.map(apiKeyRow));
  list.hidden = false;
  list.scrollTop = 0;
}

$("keys-refresh").onclick = () => loadApiKeys();
$("key-form").onsubmit = async event => {
  event.preventDefault();
  const pathPattern = $("key-path").value.trim(), note = $("key-note").value.trim();
  const issued = await dialogRequest(keyManager, () => api(keysApi, { pathPattern, note }));
  if (!issued) return;
  $("key-note").value = "";
  message("key-copy-status");
  $("key-secret").textContent = issued.key;
  keyIssued.showModal();
};
$("key-copy").onclick = async () => {
  const secret = $("key-secret");
  try {
    await navigator.clipboard.writeText(secret.textContent);
    message("key-copy-status", "已复制密钥。");
  } catch {
    secret.focus();
    window.getSelection().selectAllChildren(secret);
    message("key-copy-status", "浏览器未允许自动复制，请手动复制选中的密钥。");
  }
};
keyIssued.onclose = () => {
  $("key-secret").textContent = "";
  if (keyManager.open) loadApiKeys();
};
window.addEventListener("pagehide", () => {
  // A page restored from the back/forward cache must never reveal the key again.
  $("key-secret").textContent = "";
  if (keyIssued.open) keyIssued.close();
});

const siteFiles = $("site-files"), textEditor = $("text-editor"), textSource = $("text-source");
let fileApi, fileDirectory, textFile, textOriginal, fileHint;

function openSiteFiles(config) {
  fileApi = "services/" + encodeURIComponent(config.id) + "/";
  fileDirectory = "";
  fileHint = managed(config.kind) ? "修改后可能需要重启服务。" : "保存后立即更新网站文件。";
  $("files-title").textContent = config.name + " · 网站文件";
  $("files-list").replaceChildren();
  $("files-list").hidden = $("files-up").disabled = true;
  $("files-path").textContent = "/";
  siteFiles.showModal();
  listSiteFiles("");
}

function fileRow({ name, directory, size, editable }) {
  const path = fileDirectory ? fileDirectory + "/" + name : name;
  const row = element("li", "flex");
  const label = element("bdi", "grow truncate", name);
  label.title = name;
  const bytes = size < 1024 ? size + " B" : size < 1024 * 1024 ? (size / 1024).toFixed(1) + " KiB"
    : (size / (1024 * 1024)).toFixed(1) + " MiB";
  const link = element(directory || editable ? "button" : "div", "flex grow");
  if (directory || editable) link.onclick = () => directory ? listSiteFiles(path) : editSiteFile(path);
  link.append(icon(directory ? "folder" : "logs"), label);
  if (!directory) link.append(element("small", "", bytes));
  if (editable && !directory) link.append(icon("edit"));
  row.append(link);
  return row;
}

async function listSiteFiles(path) {
  message("files-status", "正在读取目录…");
  const listing = await dialogRequest(siteFiles, () => api(fileApi + "files?path=" + encodeURIComponent(path)));
  message("files-status", listing && !listing.entries.length ? "此目录为空。" : "");
  if (!listing) return;
  fileDirectory = listing.path;
  $("files-up").disabled = !fileDirectory;
  $("files-path").textContent = "/" + fileDirectory;
  $("files-list").replaceChildren(...listing.entries.map(fileRow));
  $("files-list").hidden = !listing.entries.length;
  $("files-list").scrollTop = 0;
}
$("files-up").onclick = () => listSiteFiles(fileDirectory.split("/").slice(0, -1).join("/"));
$("files-refresh").onclick = () => listSiteFiles(fileDirectory);

async function editSiteFile(path) {
  const file = await dialogRequest(siteFiles, () => api(fileApi + "text?path=" + encodeURIComponent(path)));
  if (!file) return;
  textFile = file;
  $("text-path").textContent = file.path;
  textSource.value = file.content;
  textOriginal = textSource.value;
  $("text-save").disabled = true;
  message("text-status", fileHint);
  message("text-error");
  textEditor.showModal();
}
textSource.oninput = () => {
  $("text-save").disabled = textSource.value === textOriginal;
  message("text-status", $("text-save").disabled ? fileHint : "有未保存的修改。" + fileHint);
};
$("text-save").onclick = async () => {
  const newline = textFile.content.match(/\r\n?|\n/)?.[0] || "\n";
  const content = textSource.value.replaceAll("\n", newline);
  const file = await dialogRequest(textEditor, () => api(fileApi + "text", { ...textFile, content }));
  if (!file) return;
  textFile = file;
  textOriginal = textSource.value;
  $("text-save").disabled = true;
  message("text-status", "文件已保存。" + fileHint);
};
textSource.onkeydown = event => {
  if (event.ctrlKey && event.key.toLowerCase() === "s") {
    event.preventDefault();
    $("text-save").click();
  }
};
function closeTextEditor() {
  if (busy) return;
  if (textSource.value === textOriginal) textEditor.close();
  else confirmChange("放弃未保存的修改？", textFile.path, "放弃修改", () => {
    $("confirm").close();
    textEditor.close();
  }, true);
}
$("text-close").onclick = $("text-back").onclick = closeTextEditor;
textEditor.oncancel = event => { event.preventDefault(); closeTextEditor(); };
textEditor.onclose = () => {
  textSource.value = textOriginal = "";
  textFile = null;
  if (siteFiles.open) listSiteFiles(fileDirectory);
};

const newsManager = $("news-manager");
const newsEditor = $("news-editor");
const newsSource = $("news-html");
const newsPreview = $("news-preview");
const newsToggle = $("news-preview-toggle");

function newsRequest(dialog, action) {
  message("news-status");
  return dialogRequest(dialog, action);
}

async function dialogRequest(dialog, action) {
  if (busy) return;
  const errorId = dialog.querySelector('[role="alert"]').id;
  message(errorId);
  busy = dialog.inert = true;
  try {
    return await action();
  } catch (error) {
    message(errorId, error.message);
  } finally {
    busy = dialog.inert = false;
  }
}

function newsUrl(name) {
  return routeUrl("/_wnginx/news/" + encodeURIComponent(name), false);
}

function newsRow({ name, size, modified }) {
  const row = element("li", "flex");
  const info = element("div", "grow");
  const title = element("div", "route");
  const label = element("bdi", "truncate", name);
  label.title = name;
  const url = newsUrl(name);
  if (url) {
    const link = element("a");
    link.href = url;
    link.target = "_blank";
    link.rel = "noopener noreferrer";
    link.append(label, icon("open"));
    title.append(link);
  } else title.append(label);
  const bytes = size < 1024 ? size + " B" : (size / 1024).toFixed(1) + " KiB";
  info.append(title, element("small", "", bytes + " · " + panelDate.format(new Date(modified))));
  const controls = element("div", "controls flex");
  const edit = button("edit", "编辑 " + name, () => editNews(name));
  const remove = button("delete", "删除 " + name, () => confirmChange(
    "删除新闻？", "将从新闻目录永久删除“" + name + "”，原链接也将失效。", "删除",
    () => changeNews($("confirm"), "delete", { name }, "已删除"), true), "remove");
  edit.append(element("span", "", "编辑"));
  remove.append(element("span", "", "删除"));
  controls.append(edit, remove);
  row.append(info, controls);
  return row;
}

async function loadNews(feedback = "") {
  if (busy) return;
  if (!newsManager.open) newsManager.showModal();
  $("news-count").textContent = "正在读取…";
  for (const id of ["news-list", "news-empty", "news-location"]) $(id).hidden = true;
  const listing = await newsRequest(newsManager, () => api("news"));
  $("news-count").textContent = listing ? listing.files.length + " 个文件" : "";
  message("news-status", feedback);
  if (!listing) return;
  $("news-directory").textContent = listing.directory;
  $("news-location").hidden = false;
  $("news-list").replaceChildren(...listing.files.map(newsRow));
  $("news-list").hidden = !listing.files.length;
  $("news-empty").hidden = !!listing.files.length;
}

async function changeNews(dialog, action, data, feedback) {
  const result = await newsRequest(dialog, async () => {
    const body = action === "upload" ? await readNewsFile(data) : data;
    return api("news/" + action, body);
  });
  if (!result) return;
  if (dialog !== newsManager) dialog.close();
  await loadNews(feedback + "“" + data.name + "”");
}

async function editNews(name) {
  const page = await newsRequest(newsManager, () => api("news?name=" + encodeURIComponent(name)));
  if (!page) return;
  $("news-name").textContent = name;
  newsSource.value = page.html;
  const crlf = page.html.includes("\r\n");
  $("news-save").onclick = () => {
    const text = newsSource.value;
    const html = crlf ? text.replaceAll("\n", "\r\n") : text;
    changeNews(newsEditor, "edit", { name, html }, "已保存");
  };
  message("news-edit-error");
  newsEditor.showModal();
}

function previewNews(preview) {
  newsSource.hidden = preview;
  newsPreview.hidden = !preview;
  newsToggle.setAttribute("aria-pressed", String(preview));
  newsToggle.replaceChildren(icon(preview ? "edit" : "eye"), preview ? "返回编辑" : "预览");
  if (preview) newsPreview.src = "/news-preview.html";
  else newsPreview.removeAttribute("src");
}

newsPreview.onload = () => {
  if (newsPreview.hidden) return;
  // Only the fixed wrapper shares the panel origin. The draft stays in its isolated child.
  const wrapper = newsPreview.contentDocument;
  const frame = wrapper?.querySelector("iframe[sandbox]");
  const base = wrapper?.querySelector("base");
  if (!frame || frame.sandbox.length || !base) {
    previewNews(false);
    return message("news-edit-error", "无法加载新闻预览，请检查面板资源后重试。");
  }
  // A remote panel may have no route to a loopback-only gateway.
  base.href = newsUrl($("news-name").textContent) ?? "about:blank";
  frame.srcdoc = newsSource.value.replace(/^\uFEFF/, "");
};
newsToggle.onclick = () => {
  message("news-edit-error");
  previewNews(newsPreview.hidden);
  if (!newsSource.hidden) newsSource.focus({ preventScroll: true });
};

async function readNewsFile(file) {
  if (!/\.html?$/i.test(file.name)) throw new Error("只能上传 .html 或 .htm 文件。");
  if (file.size > 1024 * 1024) throw new Error("新闻文件不能超过 1 MiB。");
  try {
    const html = new TextDecoder("utf-8", { fatal: true, ignoreBOM: true }).decode(await file.arrayBuffer());
    return { name: file.name, html };
  } catch {
    throw new Error("无法读取文件，请确认文件使用 UTF-8 编码。");
  }
}

$("open-news").onclick = $("news-refresh").onclick = () => loadNews();
$("news-upload").onclick = () => $("news-file").click();
$("news-file").onchange = event => {
  const [file] = event.target.files;
  event.target.value = "";
  if (file) changeNews(newsManager, "upload", file, "已上传");
};
newsEditor.onclose = () => {
  previewNews(false);
  newsSource.value = "";
};

// Neither saved HTML nor clipboard markup enters the live document directly.
// Rebuild the same small vocabulary the server permits for public notices.
const noticeTags = new Set("p div br strong b em i u s strike ul ol li h3 blockquote a".split(" "));
const noticeBody = $("notice-body");
const noticeDialog = $("notice-editor");
const noticeTabs = $("notice-types").children;
const noticeEdits = new Map();
let noticeVersion = 0, noticeType, noticeOriginal, noticePublished = false, linkRange;

function noticeApi() {
  return noticeType === "popup" ? "notice/popup" : "notice";
}

function publicLink(raw) {
  const value = raw?.trim();
  if (!/^https?:\/\/[^/\\\s]/i.test(value) || /[\u0000-\u001f\\]/.test(value)) return "";
  try {
    const url = new URL(value);
    if (url.username || url.password || !["https:", "http:"].includes(url.protocol)) return "";
    return url.href;
  } catch { return ""; }
}

function cleanNotice(source) {
  const result = document.createDocumentFragment();
  function copyChildren(from, into, depth) {
    for (const node of from.childNodes) {
      if (node.nodeType === Node.TEXT_NODE) {
        into.append(document.createTextNode(node.data));
        continue;
      }
      if (node.nodeType !== Node.ELEMENT_NODE || node.namespaceURI !== "http://www.w3.org/1999/xhtml") continue;
      const tag = node.localName;
      if (["script", "style", "template", "iframe", "object", "embed", "form", "noscript"].includes(tag)) continue;
      if (depth >= 48) {
        into.append(document.createTextNode(node.textContent));
        continue;
      }
      const href = tag === "a" && publicLink(node.getAttribute("href"));
      if (!noticeTags.has(tag) || (tag === "a" && !href)) {
        copyChildren(node, into, depth + 1);
        continue;
      }
      const clean = element(tag);
      if (href) clean.setAttribute("href", href);
      into.append(clean);
      copyChildren(node, clean, depth + 1);
    }
  }
  copyChildren(source, result, 0);
  return result;
}

function noticeHtml() {
  const container = document.createElement("div");
  container.append(cleanNotice(noticeBody));
  // DOM serialization escapes text and href. The void element and named space
  // are normalized for the server's XML fragment reader.
  return container.innerHTML.replaceAll("<br>", "<br/>").replaceAll("&nbsp;", "&#160;");
}

function updateNoticeTabs() {
  for (const tab of noticeTabs) {
    const edited = noticeEdits.has(tab.value);
    tab.setAttribute("aria-pressed", String(tab.value === noticeType));
    tab.classList.toggle("edited", edited);
    tab.title = edited ? "有未保存的修改" : "";
  }
}

function updateNotice() {
  if (!noticeOriginal) return;
  const html = noticeHtml(), title = $("notice-title").value;
  if (html !== noticeOriginal.html || title !== noticeOriginal.title)
    noticeEdits.set(noticeType, { title, html, enabled: noticePublished, original: noticeOriginal });
  else noticeEdits.delete(noticeType);
  updateNoticeTabs();
  const length = html.length;
  $("notice-size").textContent = length + " / 24000";
  $("notice-size").classList.toggle("over", length > 24000);
  message("notice-error");
  if (!$("notice-preview").hidden) {
    $("preview-heading").textContent = $("notice-title").value.trim() || "通知";
    $("preview-body").replaceChildren(cleanNotice(noticeBody));
    if (!$("preview-body").textContent.trim()) $("preview-body").textContent = "暂无正文";
  }
}

function previewNotice(preview) {
  $("notice-preview").hidden = !preview;
  $("write-box").hidden = preview;
  $("notice-preview-toggle").textContent = preview ? "返回编辑" : "预览";
  $("notice-preview-toggle").setAttribute("aria-pressed", String(preview));
  updateNotice();
}

async function loadNotice(type, feedback = "") {
  const version = ++noticeVersion;
  noticeType = type;
  noticeOriginal = null;
  updateNoticeTabs();
  if (!noticeDialog.open) noticeDialog.showModal();
  $("notice-loading").hidden = false;
  for (const id of ["notice-content", "notice-footer", "notice-retry", "notice-state", "link-row"]) $(id).hidden = true;
  message("notice-error");
  try {
    const data = noticeEdits.get(type) ?? await api(noticeApi());
    if (version !== noticeVersion) return;
    noticePublished = data.enabled;
    $("notice-title").value = data.title;
    const inert = document.implementation.createHTMLDocument("").createElement("template");
    inert.innerHTML = data.html;
    noticeBody.replaceChildren(cleanNotice(inert.content));
    for (const control of $("format").querySelectorAll("[data-command]")) control.setAttribute("aria-pressed", "false");
    noticeOriginal = data.original ?? { title: data.title, html: noticeHtml() };
    $("notice-help").textContent = feedback + (type === "popup"
      ? "每次发布或更新后，用户首次打开应用中心时会看到弹窗。点击“知道了”后，同一浏览器不再显示本次通知。"
      : "通知固定显示在应用卡片上方，长正文可展开。");
    $("notice-state").textContent = noticePublished ? "已发布" : "草稿";
    $("notice-state").classList.toggle("published", noticePublished);
    $("draft").textContent = noticePublished ? "撤下并保存草稿" : "保存草稿";
    $("publish").textContent = noticePublished ? "更新通知" : "发布通知";
    $("notice-content").hidden = $("notice-footer").hidden = $("notice-state").hidden = false;
    previewNotice(false);
    noticeDialog.scrollTop = 0;
  } catch (error) {
    if (version !== noticeVersion) return;
    message("notice-error", "读取通知失败。" + error.message);
    $("notice-retry").hidden = false;
  } finally {
    if (version === noticeVersion) $("notice-loading").hidden = true;
  }
}

async function saveNotice(enabled) {
  if (busy) return;
  const html = noticeHtml();
  if (!$("link-row").hidden) return message("notice-error", "请先应用或取消正在编辑的链接。");
  if (html.length > 24000) return message("notice-error", "正文和格式标记合计最多 24000 个字符。");
  if (enabled && !noticeBody.textContent.replace(/[\s\p{Cf}]/gu, ""))
    return message("notice-error", "请先填写通知正文。");
  busy = true;
  noticeDialog.inert = true;
  const button = $(enabled ? "publish" : "draft");
  const caption = button.textContent;
  button.textContent = "保存中…";
  try {
    const title = $("notice-title").value.trim() || "通知";
    await api(noticeApi(), {enabled, title, html});
  } catch (error) {
    return message("notice-error", error.message);
  } finally {
    busy = noticeDialog.inert = false;
    button.textContent = caption;
  }
  noticeEdits.delete(noticeType);
  const feedback = enabled ? "已发布到应用中心" : noticePublished ? "已撤下通知并保存草稿" : "已保存通知草稿";
  const [other] = noticeEdits.keys();
  if (other) {
    const name = noticeType === "popup" ? "弹窗" : "固定区域";
    await loadNotice(other, name + feedback + "。下方还有未保存的修改。");
  } else {
    noticeDialog.close();
    toast(feedback);
  }
}

function bodyRange() {
  const selection = getSelection();
  if (!selection.rangeCount) return null;
  const range = selection.getRangeAt(0);
  return noticeBody.contains(range.commonAncestorContainer) ? range : null;
}
function activeLink(range) {
  const node = range?.startContainer;
  return (node?.nodeType === Node.TEXT_NODE ? node.parentElement : node)?.closest?.("a");
}
function editLink() {
  if (!$("link-row").hidden) return;
  if (!bodyRange()) noticeBody.focus();
  linkRange = bodyRange()?.cloneRange();
  if (!linkRange) return;
  const anchor = activeLink(linkRange);
  if (anchor) linkRange.selectNodeContents(anchor);
  $("link-url").value = anchor?.getAttribute("href") || "";
  $("remove-link").hidden = !anchor;
  $("link-row").hidden = false;
  $("link-url").focus();
  $("link-url").select();
}
function restoreSelection() {
  $("link-row").hidden = true;
  noticeBody.focus();
  if (linkRange && noticeBody.contains(linkRange.commonAncestorContainer)) {
    const selection = getSelection();
    selection.removeAllRanges();
    selection.addRange(linkRange);
  }
  linkRange = null;
  message("notice-error");
}
function applyLink() {
  const url = publicLink($("link-url").value);
  if (!url) {
    message("notice-error", "请输入不含用户名和密码的完整 HTTP 或 HTTPS 地址。");
    $("link-url").focus();
    return;
  }
  restoreSelection();
  const range = bodyRange();
  if (!range) return;
  if (range.collapsed) {
    const link = element("a", "", url);
    link.href = url;
    document.execCommand("insertHTML", false, link.outerHTML);
  } else document.execCommand("createLink", false, url);
  updateNotice();
}

$("open-notice").onclick = () => loadNotice("fixed");
$("notice-retry").onclick = () => loadNotice(noticeType);
for (const tab of noticeTabs) tab.onclick = () => {
  if (busy || tab.value === noticeType) return;
  if (!$("link-row").hidden) return message("notice-error", "请先应用或取消正在编辑的链接。");
  loadNotice(tab.value);
};
noticeDialog.onclose = () => {
  ++noticeVersion;
  noticeEdits.clear();
  noticeOriginal = null;
  linkRange = null;
  noticeBody.replaceChildren();
  $("preview-body").replaceChildren();
};
$("draft").onclick = () => saveNotice(false);
$("publish").onclick = () => saveNotice(true);
$("notice-preview-toggle").onclick = () => {
  if (!$("link-row").hidden) restoreSelection();
  previewNotice($("notice-preview").hidden);
};
$("notice-title").oninput = noticeBody.oninput = updateNotice;
$("format").onmousedown = event => event.preventDefault();
for (const control of document.querySelectorAll("[data-command]")) control.onclick = () => {
  if (!$("link-row").hidden) restoreSelection();
  noticeBody.focus();
  const range = bodyRange();
  const offset = range?.startOffset;
  const text = range?.collapsed ? range.startContainer.nodeValue : null;
  document.execCommand("styleWithCSS", false, "false");
  document.execCommand(control.dataset.command);
  // Edge can move the caret to the beginning when it wraps a line in <li>.
  const after = bodyRange();
  if (control.dataset.command.endsWith("List") && text && after?.collapsed &&
      after.startContainer.nodeValue === text) {
    getSelection().collapse(after.startContainer, offset);
  }
  updateNotice();
};
document.addEventListener("selectionchange", () => {
  if (!noticeDialog.open || !bodyRange()) return;
  for (const control of document.querySelectorAll("[data-command]")) {
    control.setAttribute("aria-pressed", String(document.queryCommandState(control.dataset.command)));
  }
});
$("insert-link").onclick = editLink;
$("apply-link").onclick = applyLink;
$("cancel-link").onclick = restoreSelection;
$("remove-link").onclick = () => {
  restoreSelection();
  document.execCommand("unlink");
  updateNotice();
};
$("link-url").onkeydown = event => {
  if (!["Enter", "Escape"].includes(event.key)) return;
  event.preventDefault();
  if (event.key === "Enter") applyLink();
  else restoreSelection();
};
noticeBody.onkeydown = event => {
  if (event.ctrlKey && event.key.toLowerCase() === "k") {
    event.preventDefault();
    editLink();
  }
};
noticeBody.onpaste = event => {
  event.preventDefault();
  const plain = event.clipboardData?.getData("text/plain") || "";
  if (plain.length > 24000) return message("notice-error", "粘贴的内容超过 24000 个字符。");
  document.execCommand("insertText", false, plain);
};
noticeBody.ondrop = event => event.preventDefault();
noticeBody.onbeforeinput = event => {
  if (event.inputType === "insertFromDrop" || event.inputType.startsWith("insertFromPaste")) event.preventDefault();
};
noticeBody.onclick = event => {
  if (event.target.closest("a")) event.preventDefault();
};
$("preview-body").onclick = event => {
  const link = event.target.closest("a");
  if (!link) return;
  event.preventDefault();
  window.open(link.href, "_blank", "noopener,noreferrer");
};

refresh();
loadUpdate();
setInterval(() => {
  if (!document.hidden && !busy && !document.querySelector("dialog[open]")) refresh();
}, 5000);
setInterval(() => {
  if (!document.hidden && $("log-view").open && $("follow").checked) refreshLogs();
}, 2000);
