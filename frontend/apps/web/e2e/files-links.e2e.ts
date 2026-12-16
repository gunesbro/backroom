import { expect, test } from '@playwright/test';

// The tab row and the Files tab in a real browser: a long list is virtualized, thumbnails are asked for only near the
// edge of the list's own scrolling area, a thumbnail arriving moves nothing, the keyboard reaches everything, and the
// messages keep their scroll position and draft while another tab shows. Texts and the rules of the lists are
// covered by the Vitest suites.
declare global {
  interface Window {
    calls: { thumbnails: string[]; pages: number };
  }
}

test.use({ viewport: { width: 1000, height: 640 } });

test('FilesTab_WithManyImages_AsksForFewerThumbnailsThanRowsDrawnAndMovesNothingWhenOneArrives', async ({
  page,
}) => {
  await page.goto('/e2e/files-links.html');
  await page.getByRole('tab', { name: 'Files' }).click();
  const rows = page.getByRole('tabpanel', { name: 'Files' }).getByRole('listitem');
  await expect(rows.first()).toBeVisible();

  // Only the rows near the viewport exist, and fewer of them asked for a picture than are drawn (the overscan rows
  // beyond the list's own edge did not): the observer works on the list's scroller, not the page.
  await expect.poll(() => page.evaluate(() => window.calls.thumbnails.length)).toBeGreaterThan(0);
  const drawn = await rows.count();
  const asked = await page.evaluate(() => window.calls.thumbnails.length);
  expect(drawn).toBeLessThan(40);
  expect(asked).toBeLessThan(drawn);

  // Measured while the addresses are still on their way (the page answers after 1.5 s), then again with the pictures.
  expect(await page.locator('.bm-thumb__image').count()).toBe(0);
  const box = page.locator('.bm-thumb--64').first();
  const boxBefore = await box.boundingBox();
  const rowBefore = await rows.first().boundingBox();
  expect(boxBefore?.width).toBe(30);
  expect(boxBefore?.height).toBe(30);

  await expect(page.locator('.bm-thumb__image').first()).toBeVisible();

  // The same box and the same row, before and after the picture came.
  expect(await box.boundingBox()).toEqual(boxBefore);
  expect(await rows.first().boundingBox()).toEqual(rowBefore);
});

test('FilesTab_ScrollingOn_ReadsTheNextPageAndKeepsTheFirstRows', async ({ page }) => {
  await page.goto('/e2e/files-links.html');
  await page.getByRole('tab', { name: 'Files' }).click();
  await expect(page.getByRole('tabpanel', { name: 'Files' }).getByRole('listitem').first()).toBeVisible();

  await page.locator('.bm-tabs__scroll').evaluate((element) => {
    element.scrollTop = element.scrollHeight;
  });
  await expect.poll(() => page.evaluate(() => window.calls.pages)).toBeGreaterThan(1);
  await page.locator('.bm-tabs__scroll').evaluate((element) => {
    element.scrollTop = 0;
  });

  await expect(page.getByText('picture-0.png')).toBeVisible();
});

test('Tabs_ReachedWithRealKeyPresses_OpenWithArrowsAndLeadToTheFilterChipsAndRowButtons', async ({
  page,
}) => {
  await page.goto('/e2e/files-links.html');
  await page.getByRole('tab', { name: 'Messages' }).focus();

  await page.keyboard.press('ArrowRight');
  await expect(page.getByRole('tab', { name: 'Files' })).toBeFocused();
  await expect(page.getByRole('tab', { name: 'Files' })).toHaveAttribute('aria-selected', 'true');
  await expect(page.getByRole('button', { name: 'Download picture-0.png' })).toHaveCount(1);

  // From the selected tab, Tab goes to the first filter chip, and on through the chips to the first row's buttons.
  await page.keyboard.press('Tab');
  await expect(page.getByRole('button', { name: 'All' })).toBeFocused();
  for (let step = 0; step < 4; step++) await page.keyboard.press('Tab');
  await expect(page.getByRole('button', { name: /^Shared by/ })).toBeFocused();
  await page.keyboard.press('Tab');
  await expect(page.getByRole('button', { name: 'Download picture-0.png' })).toBeFocused();
  await page.keyboard.press('Tab');
  await expect(page.getByRole('button', { name: 'Go to the message with picture-0.png' })).toBeFocused();
  // A button shown only for hover or focus is shown while it has the focus.
  await expect(page.getByRole('button', { name: 'Go to the message with picture-0.png' })).toBeVisible();
});

test('Tabs_SwitchingAwayAndBack_KeepsTheScrollPositionAndTheDraft', async ({ page }) => {
  await page.goto('/e2e/files-links.html');
  const feed = page.getByTestId('feed');
  await feed.evaluate((element) => {
    element.scrollTop = 700;
  });
  await page.getByLabel('Write a message').fill('half a thought');

  await page.getByRole('tab', { name: 'Files' }).click();
  await expect(page.getByTestId('feed')).toBeHidden();
  await page.getByRole('tab', { name: 'Messages' }).click();

  await expect(feed).toBeVisible();
  expect(await feed.evaluate((element) => element.scrollTop)).toBe(700);
  await expect(page.getByLabel('Write a message')).toHaveValue('half a thought');
});

test.describe('In a 500 by 500 window', () => {
  test.use({ viewport: { width: 500, height: 500 } });

  test('SharerList_Opened_StaysInsideTheWindow', async ({ page }) => {
    await page.goto('/e2e/files-links.html');
    await page.getByRole('tab', { name: 'Files' }).click();
    await page.getByRole('button', { name: /^Shared by/ }).click();
    const list = page.getByRole('group', { name: 'People who can share in this conversation' });
    await expect(list).toBeVisible();

    const box = await list.boundingBox();
    expect(box).not.toBeNull();
    expect(box?.x).toBeGreaterThanOrEqual(0);
    expect(box?.y).toBeGreaterThanOrEqual(0);
    expect((box?.x ?? 0) + (box?.width ?? 0)).toBeLessThanOrEqual(500);
    expect((box?.y ?? 0) + (box?.height ?? 0)).toBeLessThanOrEqual(500);
  });
});
