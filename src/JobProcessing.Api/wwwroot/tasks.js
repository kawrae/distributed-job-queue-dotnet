const $ = selector => document.querySelector(selector);
let jobs = [];
let refreshing = false;
let sequence = 0;
let pendingReport;
const pendingChecks = new Map();
const names = { echo: "Quick system check", "csv-export": "Spreadsheet report", "demo-failure": "Failure example" };
function applyTheme(theme) {
  const isLight = theme === "light";
  document.documentElement.dataset.theme = isLight ? "light" : "dark";
  $("#theme-button").setAttribute("aria-pressed", String(isLight));
  $("#theme-button").title = isLight ? "Switch to dark mode" : "Switch to light mode";
  document.querySelector('meta[name="theme-color"]').setAttribute("content", isLight ? "#ffffff" : "#000000");
}
let savedTheme;
try { savedTheme = localStorage.getItem("queue-theme"); } catch {}
applyTheme(savedTheme === "light" ? "light" : "dark");
$("#theme-button").addEventListener("click", () => {
  const theme = document.documentElement.dataset.theme === "light" ? "dark" : "light";
  applyTheme(theme);
  try { localStorage.setItem("queue-theme", theme); } catch {}
});
$("#guide-button").addEventListener("click", () => $("#guide-dialog").showModal());
function element(tag, text, className) {
  const node = document.createElement(tag);
  if (text !== undefined) node.textContent = text;
  if (className) node.className = className;
  return node;
}
function message(selector, text, error = false) {
  const node = $(selector); node.textContent = text; node.classList.toggle("error", error);
}
async function request(path, options = {}) {
  let response;
  try { response = await fetch(path, { ...options, signal: AbortSignal.timeout(15000) }); }
  catch { throw new Error("We couldn’t reach the service. Check your connection and try again."); }
  if (!response.ok) {
    if (response.status === 429) throw new Error("The shared demo is busy or full. Wait a minute and try again; space becomes available as older tasks expire.");
    if (response.status === 413) throw new Error("This report is too large. Remove some items and try again.");
    if (response.status >= 500) throw new Error("The service is temporarily unavailable. Please try again shortly.");
    const body = await response.text();
    let detail = body;
    try { const parsed = JSON.parse(body); detail = typeof parsed === "string" ? parsed : parsed.detail || parsed.title; } catch {}
    throw new Error(detail || "We couldn’t complete that request. Refresh and try again.");
  }
  return response.json();
}
function addRow(name = "", quantity = "1") {
  const id = ++sequence;
  const row = element("div", undefined, "item-row");
  for (const [kind, label, value] of [["item", "Item", name], ["quantity", "Quantity", quantity]]) {
    const group = element("div");
    const caption = element("label", label); caption.htmlFor = `${kind}-${id}`;
    const input = element("input"); input.id = caption.htmlFor; input.dataset.field = kind; input.required = true; input.value = value;
    if (kind === "quantity") { input.type = "number"; input.min = "0"; input.max = "1000000"; input.step = "1"; }
    else { input.maxLength = 200; input.placeholder = "e.g. Notebooks"; }
    group.append(caption, input); row.append(group);
  }
  const remove = element("button", "×", "button"); remove.type = "button"; remove.setAttribute("aria-label", "Remove item");
  remove.addEventListener("click", () => { row.remove(); updateRows(); $("#add-row").focus(); });
  row.append(remove); $("#items").append(row); updateRows();
}
function updateRows() {
  const rows = $("#items").children;
  $("#add-row").disabled = rows.length >= 50;
  for (const row of rows) row.querySelector("button").disabled = rows.length === 1;
}
function sampleItems() { $("#items").replaceChildren(); addRow("Notebooks", "12"); addRow("Pens", "24"); addRow("Folders", "8"); }
$("#sample").addEventListener("click", sampleItems);
$("#add-row").addEventListener("click", () => { addRow(); $("#items").lastElementChild.querySelector("input").focus(); });
$("#timing").addEventListener("change", () => {
  const later = $("#timing").value === "later";
  $("#schedule-field").hidden = !later; $("#schedule").required = later;
});
function submission(type, payload, extra = {}) { return { type, payload, maxAttempts: 3, priority: 0, ...extra }; }
async function enqueue(body) { return request("/jobs", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) }); }
$("#report-form").addEventListener("submit", async event => {
  event.preventDefault(); const button = $("#create"); button.disabled = true;
  try {
    const reportName = $("#report-name").value.trim();
    if (!reportName) throw new Error("Give your report a name.");
    const rows = [["Item", "Quantity"], ...Array.from($("#items").children, row => [row.querySelector('[data-field="item"]').value.trim(), row.querySelector('[data-field="quantity"]').value])];
    if (rows.slice(1).some(row => !row[0])) throw new Error("Enter a name for each item.");
    const body = submission("csv-export", { reportName, rows }, { priority: Number($("#priority").value) });
    if ($("#timing").value === "later") {
      const scheduled = new Date($("#schedule").value);
      if (!Number.isFinite(scheduled.getTime()) || scheduled <= new Date() || scheduled > new Date(Date.now() + 86400000)) throw new Error("Choose a future start time within the next 24 hours.");
      body.scheduledAt = scheduled.toISOString();
    }
    if (new TextEncoder().encode(JSON.stringify(body.payload)).length > 32768) throw new Error("This report is too large. Shorten item names or remove some items.");
    const fingerprint = JSON.stringify(body);
    if (pendingReport?.fingerprint !== fingerprint) pendingReport = { fingerprint, key: crypto.randomUUID() };
    body.idempotencyKey = pendingReport.key;
    await enqueue(body); pendingReport = null;
    message("#report-message", `“${reportName}” has been added. Follow it in Recent activity below.`);
    $("#filter").value = "all"; await refresh();
  } catch (error) { message("#report-message", error.message, true); }
  finally { button.disabled = false; }
});
for (const button of document.querySelectorAll("[data-check]")) {
  button.addEventListener("click", async () => {
    const type = button.dataset.check; button.disabled = true;
    try {
      const payload = type === "csv-export" ? { reportName: "Sample report check", rows: [["Item", "Quantity"], ["Sample item", "1"]] } : { message: "Sample check from Task center" };
      if (!pendingChecks.has(type)) pendingChecks.set(type, crypto.randomUUID());
      await enqueue(submission(type, payload, { idempotencyKey: pendingChecks.get(type) }));
      pendingChecks.delete(type);
      message("#check-message", `${names[type]} started. Follow the result in Recent activity below.`);
      $("#filter").value = "all"; await refresh();
    } catch (error) { message("#check-message", error.message, true); }
    finally { button.disabled = false; }
  });
}
function display(job) {
  const type = job.type.toLowerCase();
  let payload = {}; try { payload = JSON.parse(job.payload); } catch {}
  const name = typeof payload?.reportName === "string" ? payload.reportName : names[type] || "Background task";
  const future = new Date(job.scheduledAt) > new Date();
  const date = new Date(job.scheduledAt).toLocaleString(undefined, { dateStyle: "medium", timeStyle: "short" });
  let state, detail;
  if (job.status === "succeeded") { state = type === "csv-export" ? "Ready to download" : "Completed"; detail = type === "echo" ? "The sample task finished successfully. The system can process work." : "Your task finished successfully."; }
  else if (job.status === "failed") { state = type === "demo-failure" ? "Example finished" : "Needs attention"; detail = type === "demo-failure" ? `Stopped after ${job.attempts} attempts, as expected. This example fails on purpose.` : `Couldn’t finish after ${job.attempts} attempts. Try again, or create a new report if the details need changing.`; }
  else if (job.status === "running") { state = "Working on it"; detail = `Attempt ${job.attempts} of ${job.maxAttempts}. You can leave this page while it runs.`; }
  else if (job.attempts > 0) { state = "Trying again soon"; detail = `Attempt ${job.attempts} didn’t finish. The next attempt starts no earlier than ${date}.`; }
  else { state = future ? "Scheduled" : "Waiting to start"; detail = future ? `Starts no earlier than ${date}.` : "An available processor will pick this up automatically."; }
  return { name, type, state, detail };
}
function render() {
  const selected = $("#filter").value;
  const filtered = jobs.filter(job => selected === "all" || (selected === "active" ? ["scheduled", "running"].includes(job.status) : job.status === selected));
  $("#activity-list").replaceChildren();
  $("#activity-message").textContent = filtered.length ? "" : jobs.length ? "No tasks match this view." : "No tasks yet. Create a report or run a sample check to get started.";
  for (const job of filtered) {
    const info = display(job);
    const row = element("article", undefined, "activity-row");
    const content = element("div", undefined, "activity-info");
    const status = element("span", info.state, `state ${job.status === "failed" && info.type === "demo-failure" ? "" : job.status}`);
    const time = element("time", `Added ${new Date(job.createdAt).toLocaleString()}`); time.dateTime = job.createdAt;
    content.append(element("h3", info.name), status, element("p", info.detail), time); row.append(content);
    if (job.status === "succeeded" && info.type === "csv-export") {
      const link = element("a", "Download report", "button"); link.href = `/jobs/${encodeURIComponent(job.id)}/result`; row.append(link);
    }
    if (job.status === "failed") {
      const retry = element("button", info.type === "demo-failure" ? "Repeat example" : "Try again", "button"); retry.type = "button";
      retry.addEventListener("click", async () => {
        retry.disabled = true;
        try { await request(`/jobs/${encodeURIComponent(job.id)}/retry`, { method: "POST" }); await refresh(); }
        catch (error) { message("#activity-message", error.message, true); retry.disabled = false; }
      }); row.append(retry);
    }
    $("#activity-list").append(row);
  }
}
async function refresh() {
  if (refreshing) return;
  refreshing = true;
  try {
    const [recent, workers] = await Promise.all([request("/jobs?limit=100"), request("/workers")]); jobs = recent;
    $("#api-status").classList.remove("is-error");
    $("#api-status-text").textContent = "API CONNECTED";
    $("#service").textContent = workers.length ? "Ready for work · Tasks are being picked up automatically." : "Tasks can be saved, but processing is paused. No processors are online right now.";
    $("#service").classList.toggle("warning", workers.length === 0);
    $("#activity-message").classList.remove("error"); render();
  } catch (error) {
    $("#api-status").classList.add("is-error");
    $("#api-status-text").textContent = "API DISCONNECTED";
    $("#service").textContent = "Connection interrupted · Activity may be out of date.";
    $("#service").classList.add("warning"); message("#activity-message", error.message, true);
  } finally { refreshing = false; }
}
$("#filter").addEventListener("change", render);
$("#refresh").addEventListener("click", refresh);
sampleItems(); refresh(); window.setInterval(() => { if (!document.hidden) refresh(); }, 4000);
window.addEventListener("jobs-cleared", refresh);
