import { expect, test, type Page } from '@playwright/test';

// A long text offered as a .txt file, in a real browser: the offer and the note take turns at the same spot, and the
// focus is the person's own. The rules of the text and the name are covered by the Vitest suites.
const LIMIT = 4000;

async function pasteLongText(page: Page) {
  // The page's clock is Playwright's: the waits below move it at once, not in real time.
  await page.clock.install();
  await page.goto('/e2e/long-text.html');
  const field = page.getByRole('textbox', { name: 'Message #general' });
  await field.click();
  await page.keyboard.insertText('a'.repeat(LIMIT + 1));
  const offer = page.getByRole('button', { name: 'Attach as .txt file' });
  await expect(offer).toBeVisible();
  // A pointer click right after the button appeared is not for it; nobody clicks that fast on purpose.
  await page.clock.fastForward(700);
  return { field, offer };
}

const pointOf = async (page: Page, name: string) => {
  const box = await page.getByRole('button', { name }).boundingBox();
  if (!box) throw new Error(`No box for ${name}`);
  return { x: box.x + box.width / 2, y: box.y + box.height / 2 };
};

test('LongText_WhenTheOfferIsDoubleClicked_AttachesOnceAndTheNoteStays', async ({ page }) => {
  const { field } = await pasteLongText(page);
  const { x, y } = await pointOf(page, 'Attach as .txt file');

  await page.mouse.dblclick(x, y);

  // The press of the second click must not take the focus: what is typed next goes to the field, and its space does
  // not press "Put the text back".
  await page.keyboard.type('see my notes');
  await expect(field).toContainText('see my notes');

  await expect(page.getByRole('button', { name: 'Put the text back' })).toBeVisible();
  await page.clock.fastForward(700);
  await expect(page.getByRole('button', { name: 'Put the text back' })).toBeVisible();
  await expect(page.locator('.bm-tray__list > li')).toHaveCount(1);
  await expect(field).not.toContainText('aaa');
});

test('LongText_WhenTheSameSpotIsClickedTwiceQuickly_TheSecondClickDoesNotUndo', async ({ page }) => {
  const { field } = await pasteLongText(page);
  const { x, y } = await pointOf(page, 'Attach as .txt file');

  await page.mouse.click(x, y);
  await page.clock.fastForward(120);
  await page.mouse.click(x, y);

  await expect(page.getByRole('button', { name: 'Put the text back' })).toBeVisible();
  await page.clock.fastForward(700);
  await expect(page.locator('.bm-tray__list > li')).toHaveCount(1);
  await expect(field).not.toContainText('aaa');
});

test('LongText_WhenThePutBackButtonIsUsedWithTheKeyboard_ItWorksAtOnce', async ({ page }) => {
  const { field, offer } = await pasteLongText(page);
  await offer.focus();
  await page.keyboard.press('Enter');
  const undo = page.getByRole('button', { name: 'Put the text back' });
  await expect(undo).toBeVisible();
  await undo.focus();
  await page.keyboard.press('Enter');
  await expect(field).toContainText('aaaa');
  await expect(page.getByRole('button', { name: 'Attach as .txt file' })).toBeVisible();
});

test('LongText_WhenTheFileIsRemovedWhileAnotherFieldHasTheFocus_TheFocusStays', async ({ page }) => {
  const { field, offer } = await pasteLongText(page);
  await offer.click();
  await expect(page.getByRole('button', { name: 'Put the text back' })).toBeVisible();
  await expect(page.getByText(/Ready/)).toBeVisible();

  const other = page.getByRole('textbox', { name: 'Other field' });
  await other.focus();
  // A click on the tray's button would take the focus itself: the file goes away while the person is elsewhere.
  await page.getByRole('button', { name: /^Remove / }).dispatchEvent('click');
  await expect(field).toContainText('aaaa');
  await expect(other).toBeFocused();

  await page.keyboard.type('hello');
  await expect(other).toHaveValue('hello');
  await expect(field).not.toContainText('hello');
});

test('LongText_WhenTheFileIsRemovedWhileTheFieldHasTheFocus_TheCaretIsAtTheEnd', async ({ page }) => {
  const { field, offer } = await pasteLongText(page);
  await offer.click();
  await expect(page.getByText(/Ready/)).toBeVisible();

  await field.click();
  await page.getByRole('button', { name: /^Remove / }).dispatchEvent('click');
  await expect(field).toContainText('aaaa');
  await page.keyboard.type('END');
  await expect(field).toHaveText(/aaaaEND$/);
});
