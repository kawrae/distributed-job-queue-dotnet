const clearButton = document.querySelector("#clear-jobs");
const clearMessage = document.querySelector("#clear-jobs-message");
clearButton.hidden = true;
clearButton.dataset.adminOnly = '';
window.adminReady.then(() => { clearButton.hidden = !window.adminSession.isAdmin; });

clearButton.addEventListener("click", async () => {
  if (!window.confirm("Permanently delete all completed and failed jobs in this shared workspace, including their downloads? This applies to everyone and includes jobs outside the current filter. Queued and running jobs will stay. This cannot be undone.")) return;

  clearButton.disabled = true;
  clearMessage.hidden = false;
  clearMessage.textContent = "Clearing finished jobs…";
  try {
    const response = await window.sessionFetch("/jobs/finished", { method: "DELETE", signal: AbortSignal.timeout(15000) });
    if (!response.ok) {
      throw new Error(response.status === 429
        ? "Too many requests. Wait a minute and try again."
        : "Couldn’t clear finished jobs. Please try again.");
    }
    const { deleted } = await response.json();
    clearMessage.textContent = deleted === 0
      ? "No finished jobs to clear. Queued and running jobs are unchanged."
      : `Cleared ${deleted} finished job${deleted === 1 ? "" : "s"} and their downloads. Queued and running jobs are unchanged.`;
    window.dispatchEvent(new Event("jobs-cleared"));
  } catch (error) {
    clearMessage.textContent = error.name === "TimeoutError" || error instanceof TypeError
      ? "Couldn’t confirm the result. Refresh activity before trying again."
      : error.message;
  } finally {
    clearButton.disabled = false;
  }
});
