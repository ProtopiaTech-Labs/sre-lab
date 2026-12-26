import { test, expect } from '@playwright/test';

// F1: AddItem fails when a second, different product is added to an existing cart.
const FIRST = 'OLJCESPC7Z';
const SECOND = '66VCHSJNUP';

test('adding a second, different product to the cart succeeds', async ({ browser }) => {
  // each scenario runs in a fresh browser context (new session = new cart)
  const context = await browser.newContext();
  const page = await context.newPage();

  const addToCart = async (productId: string) => {
    await page.goto(`/product/${productId}`);
    const response = page.waitForResponse(
      r => r.url().includes('/api/cart') && r.request().method() === 'POST'
    );
    await page.locator('[data-cy="product-add-to-cart"]').click();
    return response;
  };

  const first = await addToCart(FIRST);
  expect(first.status(), 'first product (new cart)').toBe(200);

  const second = await addToCart(SECOND);
  expect(second.status(), 'second, different product (existing cart)').toBe(200);

  await page.goto('/cart');
  await expect(page.locator('[data-cy="checkout-item"]')).toHaveCount(2);

  await context.close();
});
