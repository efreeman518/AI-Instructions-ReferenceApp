import { expect, test } from "@playwright/test";

test("offers active categories and retains the task's assigned inactive category", async ({ page }) => {
  const categories = [
    { id: "active", name: "Active category", isActive: true },
    { id: "assigned", name: "Assigned category", isActive: false },
    { id: "inactive", name: "Other inactive category", isActive: false },
  ];
  await page.route("**/api/v1/task-metadata", (route) => route.fulfill({ json: { categories, tags: [] } }));
  await page.route("**/api/v1/task-items/sample-task", (route) => route.fulfill({
    json: { item: { id: "sample-task", title: "Sample task", categoryId: "assigned", priority: "Medium", status: "Open" } },
  }));

  await page.goto("/tasks/sample-task");
  const picker = page.getByRole("combobox", { name: /^Category\b/ });
  await expect(picker).toHaveText("Assigned category");
  await picker.click();
  await expect(page.getByRole("option", { name: "Active category", exact: true })).toBeVisible();
  await expect(page.getByRole("option", { name: "Other inactive category" })).toHaveCount(0);
  await page.getByRole("option", { name: "Active category", exact: true }).click();
  await picker.click();
  await expect(page.getByRole("option", { name: "Assigned category" })).toHaveCount(0);
});
