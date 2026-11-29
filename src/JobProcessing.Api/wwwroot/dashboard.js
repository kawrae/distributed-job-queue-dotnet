const refreshIntervalMs = 4000;
const jobsTableBody = document.querySelector("#jobs-table-body");
const workersList = document.querySelector("#workers-list");
const apiStatus = document.querySelector("#api-status");
const apiStatusText = document.querySelector("#api-status-text");
const lastUpdated = document.querySelector("#last-updated");
const searchInput = document.querySelector("#job-search");
const statusFilter = document.querySelector("#status-filter");
const form = document.querySelector("#job-form");
const formError = document.querySelector("#form-error");
const submitButton = document.querySelector("#submit-button");
const toast = document.querySelector("#toast");
const guideDialog = document.querySelector("#guide-dialog");
const themeButton = document.querySelector("#theme-button");

let jobs = [];
let workers = [];
let isRefreshing = false;
let toastTimeout;

function applyTheme(theme) {
  const isLight = theme === "light";
  document.documentElement.dataset.theme = isLight ? "light" : "dark";
  themeButton.setAttribute("aria-pressed", String(isLight));
  themeButton.title = isLight ? "Switch to dark mode" : "Switch to light mode";
  document.querySelector('meta[name="theme-color"]').setAttribute("content", isLight ? "#ffffff" : "#000000");
}

const savedTheme = localStorage.getItem("queue-theme");
applyTheme(savedTheme === "light" ? "light" : "dark");

themeButton.addEventListener("click", () => {
  const nextTheme = document.documentElement.dataset.theme === "light" ? "dark" : "light";
  applyTheme(nextTheme);
  localStorage.setItem("queue-theme", nextTheme);
});

async function requestJson(url, options) {
  const response = await fetch(url, options);
  const contentType = response.headers.get("content-type") || "";
  let result;

  if (contentType.includes("application/json")) {
    result = await response.json();
  } else {
    result = await response.text();
  }

  if (!response.ok) {
    const message = typeof result === "string" ? result : result?.detail || result?.title;
    throw new Error(message || `Request failed (${response.status}).`);
  }

  return result;
}

function setApiStatus(connected, message) {
  apiStatus.classList.toggle("is-error", !connected);
  apiStatusText.textContent = message;
}

function makeElement(tag, className, text) {
  const element = document.createElement(tag);
  if (className) element.className = className;
  if (text !== undefined) element.textContent = text;
  return element;
}

function formatDate(value) {
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return "—";
  return new Intl.DateTimeFormat(undefined, {
    month: "short",
    day: "numeric",
    hour: "2-digit",
    minute: "2-digit"
  }).format(date);
}

function shortId(id) {
  return `${id.slice(0, 8)}…${id.slice(-4)}`;
}

function showToast(message, isError = false) {
  window.clearTimeout(toastTimeout);
  toast.textContent = message;
  toast.classList.toggle("is-error", isError);
  toast.classList.add("is-visible");
  toastTimeout = window.setTimeout(() => toast.classList.remove("is-visible"), 3600);
}

function updateMetrics() {
  const count = status => jobs.filter(job => job.status === status).length;
  document.querySelector("#metric-total").textContent = jobs.length;
  document.querySelector("#metric-queued").textContent = count("scheduled");
  document.querySelector("#metric-running").textContent = count("running");
  document.querySelector("#metric-succeeded").textContent = count("succeeded");
  document.querySelector("#metric-failed").textContent = count("failed");
  document.querySelector("#job-count").textContent = jobs.length;
}

function createDetails(job) {
  const details = makeElement("details", "job-details");
  const summary = makeElement("summary", "", "Details");
  const payload = makeElement("pre", "", job.payload);
  details.append(summary, payload);

  if (job.lastError) {
    const error = makeElement("pre", "", job.lastError);
    error.setAttribute("aria-label", "Last job error");
    details.append(error);
  }
  return details;
}

function createJobRow(job) {
  const row = document.createElement("tr");
  const identity = document.createElement("td");
  identity.append(
    makeElement("span", "job-type", job.type),
    makeElement("span", "job-id", shortId(job.id)),
    createDetails(job)
  );

  const statusCell = document.createElement("td");
  statusCell.append(makeElement("span", `status-badge status-${job.status}`, job.status));

  const attempts = document.createElement("td");
  attempts.append(
    makeElement("span", "attempts", String(job.attempts)),
    makeElement("span", "attempts-max", ` / ${job.maxAttempts}`)
  );

  const priority = makeElement("td", "priority-value", String(job.priority));
  const scheduled = makeElement("td", "scheduled-time", formatDate(job.scheduledAt));
  const actions = document.createElement("td");

  if (job.status === "succeeded" && job.type.toLowerCase() === "csv-export") {
    const download = makeElement("a", "retry-button", "Download CSV");
    download.href = `/jobs/${encodeURIComponent(job.id)}/result`;
    actions.append(download);
  }

  if (job.status === "failed") {
    const retry = makeElement("button", "retry-button", "Retry");
    retry.type = "button";
    retry.setAttribute("aria-label", `Retry job ${shortId(job.id)}`);
    retry.addEventListener("click", () => retryJob(job.id, retry));
    actions.append(retry);
  }

  row.append(identity, statusCell, attempts, priority, scheduled, actions);
  return row;
}

function renderJobs() {
  const query = searchInput.value.trim().toLowerCase();
  const selectedStatus = statusFilter.value;
  const filteredJobs = jobs.filter(job => {
    const matchesText = !query || job.type.toLowerCase().includes(query) || job.id.toLowerCase().includes(query);
    const matchesStatus = selectedStatus === "all" || job.status === selectedStatus;
    return matchesText && matchesStatus;
  });

  jobsTableBody.replaceChildren();
  document.querySelector("#empty-filter").hidden = filteredJobs.length !== 0 || jobs.length === 0;

  if (jobs.length === 0) {
    const row = document.createElement("tr");
    row.append(makeElement("td", "table-message", "No jobs yet. Enqueue one to get started."));
    row.firstElementChild.colSpan = 6;
    jobsTableBody.append(row);
    return;
  }

  if (filteredJobs.length === 0) return;
  for (const job of filteredJobs) jobsTableBody.append(createJobRow(job));
}

function renderWorkers() {
  workersList.replaceChildren();
  const activeCount = workers.length;
  document.querySelector("#worker-summary").textContent =
    `${activeCount} active worker${activeCount === 1 ? "" : "s"}`;

  if (activeCount === 0) {
    workersList.append(makeElement("span", "workers-empty", "No active workers. Start a worker service to process queued jobs."));
    return;
  }

  for (const worker of workers) {
    const chip = makeElement("span", "worker-chip", worker.workerId);
    chip.title = `Last heartbeat ${formatDate(worker.lastSeenAt)}`;
    workersList.append(chip);
  }
}

async function refreshDashboard() {
  if (isRefreshing) return;
  isRefreshing = true;
  try {
    const [jobData, workerData] = await Promise.all([
      requestJson("/jobs?limit=100"),
      requestJson("/workers")
    ]);
    jobs = jobData;
    workers = workerData;
    updateMetrics();
    renderJobs();
    renderWorkers();
    setApiStatus(true, "API CONNECTED");
    lastUpdated.textContent = `Updated ${new Intl.DateTimeFormat(undefined, {
      hour: "2-digit",
      minute: "2-digit",
      second: "2-digit"
    }).format(new Date())}`;
  } catch (error) {
    setApiStatus(false, "API DISCONNECTED");
    lastUpdated.textContent = error.message || "Could not load queue data";
  } finally {
    isRefreshing = false;
  }
}

async function retryJob(id, button) {
  button.disabled = true;
  try {
    await requestJson(`/jobs/${encodeURIComponent(id)}/retry`, { method: "POST" });
    showToast("Job queued for retry.");
    await refreshDashboard();
  } catch (error) {
    showToast(error.message, true);
  } finally {
    button.disabled = false;
  }
}

const exampleSelect = document.querySelector("#job-example");
const typeInput = document.querySelector("#job-type");
const payloadInput = document.querySelector("#job-payload");
const examplePayloads = new Map([
  ["csv-export", payloadInput.defaultValue],
  ["echo", JSON.stringify({ message: "Hello from the queue" }, null, 2)],
  ["demo-failure", "{}"]
]);

exampleSelect.addEventListener("change", () => {
  typeInput.value = exampleSelect.value;
  if (examplePayloads.has(exampleSelect.value)) {
    payloadInput.value = examplePayloads.get(exampleSelect.value);
  } else {
    typeInput.focus();
  }
});

typeInput.addEventListener("input", () => {
  const type = typeInput.value.trim().toLowerCase();
  exampleSelect.value = examplePayloads.has(type) ? type : "";
});

form.addEventListener("submit", async event => {
  event.preventDefault();
  formError.hidden = true;
  submitButton.disabled = true;
  submitButton.innerHTML = "<span aria-hidden=\"true\">…</span> Adding job";

  try {
    const payloadText = payloadInput.value;
    const payload = JSON.parse(payloadText);
    if (payload === null) throw new Error("Payload must be a JSON value other than null.");

    const scheduledValue = document.querySelector("#job-schedule").value;
    const idempotencyKey = document.querySelector("#job-idempotency").value.trim();
    const request = {
      type: typeInput.value.trim(),
      payload,
      priority: Number(document.querySelector("#job-priority").value),
      maxAttempts: Number(document.querySelector("#job-attempts").value)
    };

    if (scheduledValue) request.scheduledAt = new Date(scheduledValue).toISOString();
    if (idempotencyKey) request.idempotencyKey = idempotencyKey;

    const result = await requestJson("/jobs", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(request)
    });

    form.reset();
    document.querySelector("#job-attempts").value = "5";
    showToast(`Job ${shortId(result.id)} added to the queue.`);
    await refreshDashboard();
  } catch (error) {
    formError.textContent = error instanceof SyntaxError
      ? "Payload must be valid JSON."
      : error.message;
    formError.hidden = false;
  } finally {
    submitButton.disabled = false;
    submitButton.innerHTML = "<span aria-hidden=\"true\">＋</span> Add to queue";
  }
});

searchInput.addEventListener("input", renderJobs);
statusFilter.addEventListener("change", renderJobs);
document.querySelector("#refresh-button").addEventListener("click", refreshDashboard);
document.querySelector("#guide-button").addEventListener("click", () => guideDialog.showModal());

refreshDashboard();
window.setInterval(refreshDashboard, refreshIntervalMs);

requestJson("/demo").then(settings => {
  document.querySelector("#demo-notice").hidden = !settings.enabled;
  if (settings.enabled) {
    exampleSelect.querySelector('option[value=""]').remove();
    typeInput.readOnly = true;
    document.querySelector("#job-attempts").max = "5";
    document.querySelector("#job-priority").min = "-10";
    document.querySelector("#job-priority").max = "10";
  }
}).catch(() => {});
window.addEventListener("jobs-cleared", refreshDashboard);
