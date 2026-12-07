import { test, expect, payload, spine } from "./support/reader.js";

/** Does `action` and returns the position the reader reports after it (the newest one that matches). */
async function locationAfter(reader, action, predicate = () => true) {
    const before = reader.messages.length;
    await action();
    const matches = () => reader.messages.slice(before).filter((message) => message.type === "locationChanged" && predicate(message.payload));
    await expect.poll(() => matches().length, { message: "locationChanged" }).toBeGreaterThan(0);
    return matches().at(-1).payload;
}

/** How far, in pixels, the book is scrolled from the nearest page boundary: 0 when a whole page is on screen. */
function pageOffset(reader) {
    return reader.frame.locator("html").evaluate((root) => {
        const left = root.ownerDocument.scrollingElement.scrollLeft;
        const width = root.clientWidth;
        return Math.round(Math.abs(left - Math.round(left / width) * width));
    });
}

/**
 * Drags one finger slowly from the middle of the book by (`x`, `y`), with touch events the page sees. (Chromium's
 * scroll gesture pans the book without sending any.)
 */
async function slowTouchDrag(reader, x, y) {
    const box = await reader.page.locator("#page").boundingBox();
    const session = await reader.page.context().newCDPSession(reader.page);
    await session.send("Emulation.setTouchEmulationEnabled", { enabled: true, maxTouchPoints: 1 });
    const start = { x: Math.round(box.x + box.width / 2), y: Math.round(box.y + box.height / 2) };
    const steps = 15;

    await session.send("Input.dispatchTouchEvent", { type: "touchStart", touchPoints: [start] });
    for (let step = 1; step <= steps; step++) {
        const point = { x: start.x + Math.round(x * step / steps), y: start.y + Math.round(y * step / steps) };
        await session.send("Input.dispatchTouchEvent", { type: "touchMove", touchPoints: [point] });
        await reader.page.waitForTimeout(30);
    }
    await session.send("Input.dispatchTouchEvent", { type: "touchEnd", touchPoints: [] });
}

/** Pages through a chapter from its start, returning each page's reported position and its first character on screen. */
async function readThroughChapter(reader, href) {
    let position = await locationAfter(reader, () => reader.call("setLocator", href, 0, -1),
        (location) => location.resourceHref === href && location.page === 0);
    const positions = [];
    for (;;) {
        positions.push({ ...position, firstOnScreen: (await reader.visibleCharacters()).first });
        if (position.page >= position.pageCount - 1) {
            return positions;
        }
        const next = position.page + 1;
        position = await locationAfter(reader, () => reader.frame.locator("body").press("ArrowRight"),
            (location) => location.resourceHref === href && location.page === next);
    }
}

test.describe("booting", () => {
    test("reports shellReady and starts with the toolbar hidden", async ({ reader }) => {
        await reader.open();

        await expect(reader.page.locator(".reader-shell")).toHaveClass(/reader-shell--immersive/u);
        expect(reader.messages.map((message) => message.type)).toContain("shellReady");
        expect(await reader.call("isReaderAlive")).toBe(false);
    });

    // With no channel to the app (a WebView the platform code didn't set one up on) the reader stops at once with a
    // clear error, rather than running with nowhere to send what happens.
    test("stops with a clear error when there's no message channel to the app", async ({ reader }) => {
        const errors = [];
        reader.page.on("pageerror", (error) => errors.push(error.message));

        await reader.open({ channel: false });

        await expect.poll(() => errors).toContain("The reader has no message channel to the app.");
        expect(await reader.page.evaluate(() => typeof window.DisplayBookReader)).toBe("undefined");
    });

    test("restores stored settings and ignores invalid ones", async ({ reader }) => {
        await reader.open({ storedSettings: JSON.stringify({ version: 1, settings: { theme: "night", fontSize: "120%", lineHeight: "1.8", columnMode: "two", fontFamily: "comic-sans" } }) });

        await expect(reader.page.locator('input[name="theme"][value="night"]')).toBeChecked();
        await expect(reader.page.locator('select[name="fontFamily"]')).toHaveValue("original");
        await expect(reader.page.locator('output[data-for="fontSize"]')).toHaveText("120%");
        await expect(reader.page.locator('output[data-for="lineHeight"]')).toHaveText("1.8");
    });

    for (const [name, stored] of [["an old version", JSON.stringify({ version: 0, settings: { theme: "night" } })], ["corrupt JSON", "{ not json"]]) {
        test(`falls back to defaults for ${name}`, async ({ reader }) => {
            await reader.open({ storedSettings: stored });

            await expect(reader.page.locator('input[name="theme"][value="original"]')).toBeChecked();
        });
    }
});

test.describe("opening a publication", () => {
    test("shows the first chapter, the title and the contents", async ({ reader }) => {
        await reader.open();
        await reader.load();

        await expect(reader.page.locator("#book-title")).toHaveText("The Test Book");
        await expect(reader.page.locator("#book-author")).toHaveText("Ada Author");
        await expect(reader.page).toHaveTitle("The Test Book · EPUB Reader");
        await expect(reader.page.locator("#reader-loading")).toBeHidden();
        await expect(reader.location()).toHaveText(/^Cover · Page 1 of \d+$/u);
        await expect(reader.page.locator("#contents-list a")).toHaveText(["Cover", "Chapter One", "Chapter Two", "The Middle"]);
        await expect(reader.page.locator('#contents-list a[aria-current="page"]')).toHaveText("Cover");
        expect(reader.lastOf("readerReady").payload).toMatchObject({ resourceHref: spine[0].href, page: 0 });
        expect(await reader.call("isReaderAlive")).toBe(true);
        // The cover chapter is a single image, laid out as a cover page.
        await expect(reader.frame.locator("html")).toHaveClass(/cover-page/u);
    });

    // Where a book opens is the app's doing, not the user's: reported as theirs, the first chapter was synced to other
    // devices as the newest position, over the one the app was about to open. A resize re-reports the position with no
    // input from the user, so it still counts as set by the app.
    test("a book's opening position is reported as set by the app", async ({ reader }) => {
        await reader.open();
        await reader.load();
        const before = reader.messages.length;
        const reported = () => reader.messages.slice(before).filter((message) => message.type === "locationChanged");

        await reader.page.setViewportSize({ width: 900, height: 500 });

        await expect.poll(() => reported().length).toBeGreaterThan(0);
        expect(reported().map((message) => message.payload.setByApp)).not.toContain(false);
    });

    // A book opened with no position of its own is sent an empty one: the reader answers with where it opened, so the
    // app saves that at once. As set by the app, it isn't synced.
    test("an empty position from the app is answered with where the book opened", async ({ reader }) => {
        await reader.open();
        await reader.load();

        const answer = await locationAfter(reader, () => reader.call("setLocator", "", 0, -1));

        expect(answer).toMatchObject({ resourceHref: spine[0].href, page: 0, setByApp: true });
    });

    test("rejects a publication without a spine", async ({ reader }) => {
        await reader.open();

        await reader.call("loadPublication", payload({ spine: [] }));

        const error = await reader.waitForMessage("readerError");
        expect(error.payload.message).toBe("The reader did not receive a publication to open.");
        await expect(reader.page.locator("#reader-error")).toBeVisible();
        await expect(reader.location()).toHaveText("Unable to open publication");
    });

    test("reports a combined document with no chapters", async ({ reader }) => {
        await reader.open();
        reader.combined = (await import("./support/reader.js")).combinedDocument({ sections: false });

        await reader.call("loadPublication", payload());

        const error = await reader.waitForMessage("readerError");
        expect(error.payload.message).toBe("The combined reading document is missing its chapters.");
    });

    test("opens a second book in the same shell", async ({ reader }) => {
        await reader.open();
        await reader.load();
        await reader.call("setLocator", spine[2].href, 0, -1);

        await reader.load(payload({ title: "Another Book", author: "", coverHref: null, toc: [] }));

        await expect(reader.page.locator("#book-title")).toHaveText("Another Book");
        await expect(reader.location()).toHaveText(/^Page 1 of \d+$/u);
        await expect(reader.page.locator("#contents-list a")).toHaveCount(0);
    });

    test("a newer publication supersedes one still loading", async ({ reader }) => {
        await reader.open();

        await reader.page.evaluate((value) => {
            window.DisplayBookReader.loadPublication({ ...value, title: "First" });
            window.DisplayBookReader.loadPublication({ ...value, title: "Second" });
        }, payload());

        await reader.waitForMessage("readerReady");
        await expect(reader.page.locator("#book-title")).toHaveText("Second");
    });
});

test.describe("messages to the app", () => {
    test("messages sent back to back all arrive, in order", async ({ reader }) => {
        await reader.open();
        await reader.load();
        const before = reader.messages.length;

        await reader.page.evaluate(() => {
            for (const theme of ["night", "sepia", "paper"]) {
                window.DisplayBookReader.setSettings({ theme });
            }
        });

        // Messages arrive in order, so once the last has come the others have too.
        await reader.waitForMessage("themeChanged", (message) => message.theme === "paper");
        expect(reader.messages.slice(before)
            .filter((message) => message.type === "themeChanged")
            .map((message) => message.payload.theme)).toEqual(["night", "sepia", "paper"]);
    });

    // The book's frame is loading while these are sent; they mustn't stop it.
    test("messages sent while a book loads don't stop it loading", async ({ reader }) => {
        await reader.open();

        const sent = await reader.page.evaluate(async (value) => {
            const back = document.getElementById("reader-back");
            window.DisplayBookReader.loadPublication(value);
            let count = 0;
            const start = performance.now();
            while (performance.now() - start < 50) {
                back.click();
                count++;
                await new Promise((resolve) => setTimeout(resolve, 1));
            }
            return count;
        }, payload());

        await reader.waitForMessage("readerReady");
        await expect(reader.page.locator("#book-title")).toHaveText("The Test Book");
        await expect.poll(() => reader.messages.filter((message) => message.type === "requestExit").length).toBe(sent);
    });
});

test.describe("turning pages", () => {
    test.beforeEach(async ({ reader }) => {
        await reader.open();
        await reader.load();
        await reader.call("setLocator", spine[1].href, 0, -1);
        await expect(reader.location()).toHaveText(/^Chapter One · Page 1 of \d+$/u);
    });

    // The page buttons are never displayed (EpubText.css hides them; pages turn by tap, swipe
    // or key), but they are still wired up, so they are clicked from script.
    test("next and previous buttons move a page at a time", async ({ reader }) => {
        await reader.page.locator("#next-page").evaluate((button) => button.click());
        await expect(reader.location()).toHaveText(/Page 2 of/u);

        await reader.page.locator("#previous-page").evaluate((button) => button.click());
        await expect(reader.location()).toHaveText(/Page 1 of/u);
        await expect.poll(() => reader.lastOf("locationChanged")?.payload.resourceHref).toBe(spine[1].href);
    });

    test("keys move through the chapter", async ({ reader }) => {
        await reader.frame.locator("body").press("ArrowRight");
        await expect(reader.location()).toHaveText(/Page 2 of/u);
        await reader.frame.locator("body").press("PageDown");
        await expect(reader.location()).toHaveText(/Page 3 of/u);
        await reader.frame.locator("body").press("ArrowLeft");
        await expect(reader.location()).toHaveText(/Page 2 of/u);
        await reader.frame.locator("body").press("PageUp");
        await expect(reader.location()).toHaveText(/Page 1 of/u);
        await reader.frame.locator("body").press("End");
        const pages = Number((await reader.location().textContent()).match(/of (\d+)/u)[1]);
        await expect(reader.location()).toHaveText(new RegExp(`Page ${pages} of ${pages}`, "u"));
        await reader.frame.locator("body").press("Home");
        await expect(reader.location()).toHaveText(/Page 1 of/u);
        await reader.frame.locator("body").press(" ");
        await expect(reader.location()).toHaveText(/Page 2 of/u);
    });

    test("moving past the end of a chapter opens the next, and back opens the previous at its end", async ({ reader }) => {
        await reader.frame.locator("body").press("End");
        await reader.frame.locator("body").press("ArrowRight");
        await expect(reader.location()).toHaveText(/^Chapter Two · Page 1 of/u);

        await reader.frame.locator("body").press("ArrowLeft");
        await expect(reader.location()).toHaveText(/^Chapter One · Page (\d+) of \1$/u);
    });

    // The app syncs the reported position to other devices, which resume by its character offset: going back into a
    // chapter has to report where it lands, its last page, not the chapter's start.
    test("going back into the previous chapter reports its last page", async ({ reader }) => {
        await reader.frame.locator("body").press("End");
        const end = await reader.waitForMessage("locationChanged", (location) =>
            location.resourceHref === spine[1].href && location.page === location.pageCount - 1 && location.pageCount > 1);
        await reader.frame.locator("body").press("ArrowRight");
        await reader.waitForMessage("locationChanged", (location) => location.resourceHref === spine[2].href);
        const before = reader.messages.length;

        await reader.frame.locator("body").press("ArrowLeft");
        await expect(reader.location()).toHaveText(/^Chapter One · Page (\d+) of \1$/u);
        await expect.poll(() => reader.messages.slice(before).filter((message) => message.type === "locationChanged").length).toBeGreaterThan(0);
        await reader.page.waitForTimeout(500);

        const reported = reader.messages.slice(before).filter((message) => message.type === "locationChanged").map((message) => message.payload);
        expect(reported.at(-1)).toMatchObject({
            resourceHref: spine[1].href,
            page: end.payload.pageCount - 1,
            pageCount: end.payload.pageCount,
            charOffset: end.payload.charOffset
        });
    });

    test("tapping the edges turns pages and the middle toggles the toolbar", async ({ reader }) => {
        const box = await reader.page.locator("#page").boundingBox();
        await reader.page.mouse.click(box.x + box.width * 0.95, box.y + box.height / 2);
        await expect(reader.location()).toHaveText(/Page 2 of/u);
        await reader.page.mouse.click(box.x + box.width * 0.05, box.y + box.height / 2);
        await expect(reader.location()).toHaveText(/Page 1 of/u);

        await reader.page.mouse.click(box.x + box.width / 2, box.y + box.height / 2);
        await expect(reader.page.locator(".reader-shell")).not.toHaveClass(/reader-shell--immersive/u);
        await reader.waitForMessage("chromeVisibilityChanged", (message) => message.visible === true);
    });

    test("swiping turns pages", async ({ reader }) => {
        const swipe = (fromX, toX) => reader.frame.locator("body").evaluate((body, [from, to]) => {
            const options = { bubbles: true, clientY: 200 };
            body.dispatchEvent(new PointerEvent("pointerdown", { ...options, clientX: from }));
            body.dispatchEvent(new PointerEvent("pointerup", { ...options, clientX: to }));
        }, [fromX, toX]);

        await swipe(600, 300);
        await expect(reader.location()).toHaveText(/Page 2 of/u);
        await swipe(300, 600);
        await expect(reader.location()).toHaveText(/Page 1 of/u);
        // Too short to count as a swipe.
        await swipe(300, 320);
        await expect(reader.location()).toHaveText(/Page 1 of/u);
    });

    // A page turns whole or not at all. A finger dragged slowly across the page used to be panned by the browser
    // itself, which takes the touch over (the page never sees it lift) and stopped the book wherever the finger did,
    // partway between two pages. The browser no longer pans the pages sideways; the drag turns the page instead.
    test("a finger dragged slowly across the page turns it whole", async ({ reader }) => {
        await reader.frame.locator("body").press("ArrowRight");
        await expect(reader.location()).toHaveText(/Page 2 of/u);
        const box = await reader.page.locator("#page").boundingBox();
        const session = await reader.page.context().newCDPSession(reader.page);
        const drag = (xDistance) => session.send("Input.synthesizeScrollGesture", {
            x: Math.round(box.x + box.width / 2),
            y: Math.round(box.y + box.height / 2),
            xDistance,
            yDistance: 0,
            speed: 100,
            gestureSourceType: "touch"
        });

        await drag(-150);
        await expect(reader.location()).toHaveText(/Page 3 of/u);
        await expect.poll(() => pageOffset(reader)).toBe(0);

        await drag(150);
        await expect(reader.location()).toHaveText(/Page 2 of/u);
        await expect.poll(() => pageOffset(reader)).toBe(0);
    });

    // iOS's WebKit pans the book's frame sideways whatever its touch-action says (#52): there a slow drag was taken
    // over as a pan, the swipe handler never saw the finger lift, and the book settled back on the page it started
    // from. With touch-action turned off, Chromium does the same to a drag made of touch events, unless the reader
    // stops the pan itself.
    test("a slow drag turns the page where the browser would pan it anyway", async ({ reader }) => {
        await reader.frame.locator("html").evaluate((root) => root.style.setProperty("touch-action", "auto", "important"));
        await reader.frame.locator("body").press("ArrowRight");
        await expect(reader.location()).toHaveText(/Page 2 of/u);
        await expect.poll(() => pageOffset(reader)).toBe(0);

        await slowTouchDrag(reader, -150, 0);

        await expect(reader.location()).toHaveText(/Page 3 of/u);
        await expect.poll(() => pageOffset(reader)).toBe(0);
    });

    test("the browser doesn't pan pages sideways, but scrolls a continuous book", async ({ reader }) => {
        const touchAction = () => reader.frame.locator("html").evaluate((root) => getComputedStyle(root).touchAction);
        expect(await touchAction()).toBe("pan-y pinch-zoom");

        await reader.showChrome();
        await reader.page.locator("#settings-toggle").click();
        await reader.page.locator('select[name="paginationMode"]').selectOption("scroll");

        await expect.poll(touchAction).toBe("auto");
    });

    // Two fingers on a touchpad scroll sideways: that turns a whole page, once per gesture.
    test("a sideways touchpad scroll turns a whole page", async ({ reader }) => {
        const box = await reader.page.locator("#page").boundingBox();
        await reader.page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);

        for (let step = 0; step < 4; step++) {
            await reader.page.mouse.wheel(30, 0);
        }

        await expect(reader.location()).toHaveText(/Page 2 of/u);
        await expect.poll(() => pageOffset(reader)).toBe(0);
        await reader.page.waitForTimeout(400);
        await reader.page.mouse.wheel(-120, 0);
        await expect(reader.location()).toHaveText(/Page 1 of/u);
        await expect.poll(() => pageOffset(reader)).toBe(0);
    });

    test("the progress slider jumps through the book", async ({ reader }) => {
        await reader.page.locator("#book-progress").evaluate((slider) => {
            slider.value = "800";
            slider.dispatchEvent(new Event("input", { bubbles: true }));
            slider.dispatchEvent(new Event("change", { bubbles: true }));
        });
        await expect(reader.location()).toHaveText(/^The Middle · /u);
        await expect(reader.page.locator("#book-progress")).toHaveAttribute("aria-valuetext", /% through book$/u);

        await reader.page.locator("#book-progress").evaluate((slider) => {
            slider.value = "1000";
            slider.dispatchEvent(new Event("change", { bubbles: true }));
        });
        await expect(reader.location()).toHaveText(/^The Middle · Page (\d+) of \1$/u);
    });

    // Each press turns a page from the one the last press turned to, though that page is still scrolling into view.
    test("quick page turns each turn one more page", async ({ reader }) => {
        for (let press = 0; press < 3; press++) {
            await reader.frame.locator("body").press("ArrowRight");
        }

        await expect(reader.location()).toHaveText(/Page 4 of/u);
        await expect.poll(() => pageOffset(reader)).toBe(0);
        await reader.page.waitForTimeout(500);
        await expect(reader.location()).toHaveText(/Page 4 of/u);
    });
});

// The book's scroll events are fired at the frame's document, not at its scrollingElement, where they used to be
// listened for and so never heard.
test.describe("scrolling the book", () => {
    test.beforeEach(async ({ reader }) => {
        await reader.open();
        await reader.load();
        await reader.call("setLocator", spine[1].href, 0, -1);
        await expect(reader.location()).toHaveText(/^Chapter One · Page 1 of \d+$/u);
    });

    test("scrolling a continuous book reports where it was scrolled to", async ({ reader }) => {
        await reader.call("setSettings", { paginationMode: "scroll" });
        await expect(reader.location()).toHaveText("Chapter One · Continuous scroll");
        const box = await reader.page.locator("#page").boundingBox();
        await reader.page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);

        const scrolled = await locationAfter(reader, () => reader.page.mouse.wheel(0, 800), (location) => location.charOffset > 0);

        expect(scrolled).toMatchObject({ resourceHref: spine[1].href, setByApp: false });
        expect(scrolled.charOffset).toBeLessThanOrEqual((await reader.visibleCharacters()).first);
    });

    // The reader stops the browser panning a sideways drag in pages, not a finger scrolling a continuous book.
    test("a finger scrolls a continuous book", async ({ reader }) => {
        await reader.call("setSettings", { paginationMode: "scroll" });
        await expect(reader.location()).toHaveText("Chapter One · Continuous scroll");

        const scrolled = await locationAfter(reader, () => slowTouchDrag(reader, 0, -300), (location) => location.charOffset > 0);

        expect(scrolled).toMatchObject({ resourceHref: spine[1].href, setByApp: false });
    });

    // Something other than a page turn scrolling the book (selecting text past the page's edge, the focus moving to a
    // link on another page) stopped it partway between two pages, with the page number still the one it left.
    test("a scroll that stops between two pages settles on the nearer one, whole", async ({ reader }) => {
        const settled = await locationAfter(reader, () => reader.frame.locator("html").evaluate((root) => {
            root.ownerDocument.scrollingElement.scrollLeft = root.clientWidth * 1.3;
        }), (location) => location.page === 1);

        expect(settled).toMatchObject({ resourceHref: spine[1].href, page: 1 });
        await expect(reader.location()).toHaveText(/Page 2 of/u);
        await expect.poll(() => pageOffset(reader)).toBe(0);
    });

    test("the lookup button follows its selection as the book scrolls", async ({ reader }) => {
        await reader.call("setSettings", { paginationMode: "scroll" });
        await expect(reader.location()).toHaveText("Chapter One · Continuous scroll");
        await reader.frame.locator("section#chapter-1 p").nth(5).selectText();
        const button = reader.page.locator("#lookup-button");
        await expect(button).toBeVisible();
        const top = () => button.evaluate((element) => Number.parseFloat(element.style.top));
        const before = await top();

        await reader.frame.locator("html").evaluate((root) => { root.ownerDocument.scrollingElement.scrollTop += 40; });

        await expect.poll(top).toBeCloseTo(before - 40, 0);
    });
});

test.describe("links in the book", () => {
    test.beforeEach(async ({ reader }) => {
        await reader.open();
        await reader.load();
        await reader.call("setLocator", spine[1].href, 0, -1);
        await reader.frame.locator("body").press("End");
    });

    test("an internal link opens the target chapter at its fragment", async ({ reader }) => {
        await reader.frame.locator("#internal-link").click();

        await expect(reader.location()).toHaveText(/^The Middle · Page \d+ of/u);
        await expect(reader.location()).not.toHaveText(/Page 1 of/u);
    });

    test("external and mail links are handed to the app", async ({ reader }) => {
        await reader.frame.locator("#external-link").click();
        await reader.frame.locator("#mail-link").click();
        await reader.waitForMessage("openExternalLink", (message) => message.url === "mailto:author@example.com");

        const urls = reader.messages.filter((message) => message.type === "openExternalLink").map((message) => message.payload.url);
        expect(urls).toEqual(["https://example.com/more", "mailto:author@example.com"]);
    });

    test("links that go nowhere leave the reader where it is", async ({ reader }) => {
        const before = await reader.location().textContent();

        await reader.frame.locator("#missing-link").click();
        await reader.frame.locator("#ftp-link").click();

        await expect(reader.location()).toHaveText(before);
        expect(reader.messages.some((message) => message.type === "openExternalLink")).toBe(false);
    });
});

test.describe("toolbar and panels", () => {
    test.beforeEach(async ({ reader }) => {
        await reader.open();
        await reader.load();
        await reader.showChrome();
    });

    test("the contents panel jumps to a chapter and closes", async ({ reader }) => {
        await reader.page.locator("#contents-toggle").click();
        await expect(reader.page.locator("#contents-panel")).toBeVisible();

        await reader.page.locator("#contents-list a", { hasText: "Chapter Two" }).click();

        await expect(reader.location()).toHaveText(/^Chapter Two · /u);
        await expect(reader.page.locator("#contents-panel")).toBeHidden();
        await expect(reader.page.locator('#contents-list a[aria-current="page"]')).toHaveText("Chapter Two");
    });

    test("panels close with their buttons, their toggles and Escape", async ({ reader }) => {
        const contents = reader.page.locator("#contents-panel");
        const settings = reader.page.locator("#settings-panel");

        await reader.page.locator("#contents-toggle").click();
        await reader.page.locator("#contents-toggle").click();
        await expect(contents).toBeHidden();
        await reader.page.locator("#contents-toggle").click();
        await reader.page.locator("#contents-close").click();
        await expect(contents).toBeHidden();
        await reader.page.locator("#contents-toggle").click();
        await reader.page.keyboard.press("Escape");
        await expect(contents).toBeHidden();

        await reader.page.locator("#settings-toggle").click();
        await expect(settings).toBeVisible();
        await reader.page.keyboard.press("Escape");
        await expect(settings).toBeHidden();
        await reader.page.locator("#settings-toggle").click();
        await reader.page.locator("#settings-toggle").click();
        await expect(settings).toBeHidden();
        await reader.page.locator("#settings-toggle").click();
        await reader.page.locator("#settings-close").click();
        await expect(settings).toBeHidden();
        await reader.page.keyboard.press("Escape");
    });

    test("hiding the toolbar closes any open panel", async ({ reader }) => {
        await reader.page.locator("#settings-toggle").click();

        // The open panel covers the middle of the window, so the tap goes to the page directly.
        await reader.frame.locator("body").evaluate((body) => {
            const width = body.ownerDocument.documentElement.clientWidth;
            body.dispatchEvent(new MouseEvent("click", { bubbles: true, clientX: width / 2, clientY: 200 }));
        });

        await expect(reader.page.locator(".reader-shell")).toHaveClass(/reader-shell--immersive/u);
        await expect(reader.page.locator("#settings-panel")).toBeHidden();
    });

    test("the back button asks the app to close the reader", async ({ reader }) => {
        await reader.page.locator("#reader-back").click();
        await reader.waitForMessage("requestExit");

        expect(reader.messages.filter((message) => message.type === "requestExit")).toHaveLength(1);
    });
});

test.describe("settings", () => {
    test.beforeEach(async ({ reader }) => {
        await reader.open();
        await reader.load();
        await reader.call("setLocator", spine[1].href, 0, -1);
        await reader.showChrome();
        await reader.page.locator("#settings-toggle").click();
    });

    test("themes restyle the book and are reported to the app", async ({ reader }) => {
        for (const theme of ["night", "sepia", "paper", "original"]) {
            await reader.page.locator(`input[name="theme"][value="${theme}"]`).check();
            await reader.waitForMessage("themeChanged", (message) => message.theme === theme);
        }

        await reader.page.locator('input[name="theme"][value="night"]').check();
        await expect.poll(() => reader.frame.locator("html").evaluate((root) => root.style.getPropertyValue("--USER__backgroundColor"))).toBe("#1c2430");
        const stored = await reader.page.evaluate(() => JSON.parse(window.localStorage.getItem("displaybook.reader.settings.v1")));
        expect(stored.settings.theme).toBe("night");
    });

    test("every typography control reaches the book", async ({ reader }) => {
        const choices = {
            fontFamily: "serif", lineLength: "65ch", textAlignment: "justify", hyphenation: "auto",
            paragraphSpacing: "0.35em", paragraphIndent: "1em", imageTreatment: "dim-invert",
            fontWeight: "700", wordSpacing: "0.08em", letterSpacing: "0.03em"
        };
        for (const [name, value] of Object.entries(choices)) {
            await reader.page.locator(`select[name="${name}"]`).selectOption(value);
        }
        await reader.page.locator('input[name="fontSize"]').fill("130");
        await reader.page.locator('input[name="lineHeight"]').fill("1.8");

        const style = (name) => reader.frame.locator("html").evaluate((root, variable) => root.style.getPropertyValue(variable), name);
        await expect.poll(() => style("--USER__fontSize")).toBe("130%");
        expect(await style("--USER__lineHeight")).toBe("1.8");
        expect(await style("--USER__textAlign")).toBe("justify");
        expect(await style("--USER__invertImages")).toBe("1");
        await expect(reader.page.locator('output[data-for="fontSize"]')).toHaveText("130%");

        await reader.page.locator("#settings-reset").click();
        await expect.poll(() => style("--USER__fontSize")).toBe("100%");
        expect(await style("--USER__textAlign")).toBe("");
        await expect(reader.page.locator('output[data-for="lineHeight"]')).toHaveText("Original");
    });

    test("continuous scroll replaces pages and paging comes back", async ({ reader }) => {
        await reader.page.locator('select[name="paginationMode"]').selectOption("scroll");
        await expect(reader.location()).toHaveText("Chapter One · Continuous scroll");

        await reader.page.keyboard.press("Escape");
        await reader.frame.locator("html").evaluate((root) => { root.ownerDocument.scrollingElement.scrollTop = 600; });
        await reader.page.locator("#next-page").evaluate((button) => button.click());
        await expect(reader.location()).toHaveText("Chapter Two · Continuous scroll");
        await reader.page.locator("#previous-page").evaluate((button) => button.click());
        await expect(reader.location()).toHaveText("Chapter One · Continuous scroll");
        await reader.page.locator("#book-progress").evaluate((slider) => {
            slider.value = "300";
            slider.dispatchEvent(new Event("change", { bubbles: true }));
        });
        await reader.call("setLocator", spine[2].href, 0, 100);
        await expect(reader.location()).toHaveText("Chapter Two · Continuous scroll");
        await reader.call("setSettings", { lineHeight: "2" });

        await reader.call("setSettings", { paginationMode: "paged" });
        await expect(reader.location()).toHaveText(/^Chapter Two · Page \d+ of/u);
    });

    test("two columns are used on a wide window", async ({ reader }) => {
        await reader.page.setViewportSize({ width: 1400, height: 800 });
        await reader.page.locator('select[name="columnMode"]').selectOption("two");

        await expect.poll(() => reader.frame.locator("html").evaluate((root) => root.style.getPropertyValue("--USER__colCount"))).toBe("2");
        await reader.page.keyboard.press("Escape");
        // The new layout can still be settling (a later re-measure lands back on page 1), so
        // press End again until the last page sticks.
        await expect(async () => {
            await reader.frame.locator("body").press("End");
            await expect(reader.location()).toHaveText(/Page (\d+) of \1/u, { timeout: 1000 });
        }).toPass();
    });
});

test.describe("positions from the app", () => {
    test.beforeEach(async ({ reader }) => {
        await reader.open();
        await reader.load();
    });

    test("setLocator opens a chapter at a page", async ({ reader }) => {
        await reader.call("setLocator", spine[2].href, 2, -1);

        await expect(reader.location()).toHaveText(/^Chapter Two · Page 3 of/u);
        await reader.waitForMessage("locationChanged", (message) => message.resourceHref === spine[2].href && message.page === 2);
    });

    // What another device's position does when the app applies it: a chapter's last page, captured where that page
    // was reported, has to open there, not at the chapter's start.
    test("setLocator opens another chapter at the last page it reported", async ({ reader }) => {
        await reader.call("setLocator", spine[1].href, 0, -1);
        await reader.frame.locator("body").press("End");
        const end = await reader.waitForMessage("locationChanged", (location) =>
            location.resourceHref === spine[1].href && location.page === location.pageCount - 1 && location.pageCount > 1);
        await reader.call("setLocator", spine[2].href, 0, -1);
        await expect(reader.location()).toHaveText(/^Chapter Two · Page 1 of/u);

        await reader.call("setLocator", spine[1].href, end.payload.page, end.payload.charOffset);

        await expect(reader.location()).toHaveText(/^Chapter One · Page (\d+) of \1$/u);
    });

    // The same, with the position captured on a narrow device (a tablet) and applied on a wide one (a desktop window
    // with two columns), as when it's synced from one to the other: it opens the page showing where the tablet's last
    // page starts. Here that's the spread before the last, which has all but the chapter's final line.
    test("setLocator opens a last page captured in a different layout where its text is", async ({ reader }) => {
        await reader.page.setViewportSize({ width: 420, height: 800 });
        await reader.call("setLocator", spine[1].href, 0, -1);
        await reader.frame.locator("body").press("End");
        const end = await reader.waitForMessage("locationChanged", (location) =>
            location.resourceHref === spine[1].href && location.page === location.pageCount - 1 && location.pageCount > 1);
        const { first: lastPageStart } = await reader.visibleCharacters();
        await reader.page.setViewportSize({ width: 1400, height: 800 });
        await reader.call("setLocator", spine[2].href, 0, -1);
        await expect(reader.location()).toHaveText(/^Chapter Two · Page 1 of/u);

        const opened = await locationAfter(reader, () => reader.call("setLocator", spine[1].href, end.payload.page, end.payload.charOffset),
            (location) => location.resourceHref === spine[1].href);

        expect(opened.page).toBeGreaterThan(0);
        const { first, last } = await reader.visibleCharacters();
        expect(lastPageStart).toBeGreaterThanOrEqual(first);
        expect(lastPageStart).toBeLessThanOrEqual(last);
    });

    // The app syncs only the user's moves: where the reader arrives because the app sent it isn't a new position.
    test("positions the app sets are reported as such until the user moves on", async ({ reader }) => {
        await reader.call("setLocator", spine[2].href, 0, -1);
        const set = await reader.waitForMessage("locationChanged", (location) => location.resourceHref === spine[2].href && location.page === 0);
        expect(set.payload.setByApp).toBe(true);

        await reader.frame.locator("body").press("ArrowRight");

        const moved = await reader.waitForMessage("locationChanged", (location) => location.resourceHref === spine[2].href && location.page === 1);
        expect(moved.payload.setByApp).toBe(false);
    });

    // A position is the first character on the page, so another device, whatever its page size, opens the page of its
    // own layout that shows the text the reader had reached. The last page, only partly filled, too.
    test("positions report the first character on the page", async ({ reader }) => {
        await reader.page.setViewportSize({ width: 420, height: 800 });

        for (const position of await readThroughChapter(reader, spine[2].href)) {
            expect(position.charOffset).toBe(position.firstOnScreen);
        }
    });

    for (const [from, to] of [[{ width: 420, height: 800 }, { width: 1400, height: 800 }], [{ width: 1400, height: 800 }, { width: 420, height: 800 }]]) {
        test(`a position from a ${from.width}px wide window opens the page of a ${to.width}px one that shows it`, async ({ reader }) => {
            await reader.page.setViewportSize(from);
            const positions = await readThroughChapter(reader, spine[2].href);
            await locationAfter(reader, () => reader.page.setViewportSize(to), (location) => location.pageCount !== positions[0].pageCount);

            for (const position of positions) {
                await locationAfter(reader, () => reader.call("setLocator", position.resourceHref, position.page, position.charOffset),
                    (location) => location.setByApp);
                const { first, last } = await reader.visibleCharacters();
                expect(position.firstOnScreen, `page ${position.page + 1} of ${position.pageCount}`).toBeGreaterThanOrEqual(first);
                expect(position.firstOnScreen, `page ${position.page + 1} of ${position.pageCount}`).toBeLessThanOrEqual(last);
            }
        });
    }

    test("a position in the right-hand column of a spread opens that spread", async ({ reader }) => {
        await reader.page.setViewportSize({ width: 1400, height: 800 });
        await locationAfter(reader, () => reader.call("setLocator", spine[2].href, 0, -1), (location) => location.page === 0);
        const { fromX: rightOfMiddle } = await reader.visibleCharacters(0.7);
        expect(rightOfMiddle).not.toBeNull();
        await locationAfter(reader, () => reader.call("setLocator", spine[2].href, 1, -1), (location) => location.page === 1);

        const opened = await locationAfter(reader, () => reader.call("setLocator", spine[2].href, 1, rightOfMiddle));

        expect(opened.page).toBe(0);
    });

    test("setLocator resolves a character offset", async ({ reader }) => {
        await reader.call("setLocator", spine[3].href, 0, 5000);
        await expect(reader.location()).not.toHaveText(/^The Middle · Page 1 of/u);

        // Within the chapter already open, too.
        await reader.call("setLocator", spine[3].href, 0, 10);
        await expect(reader.location()).toHaveText(/^The Middle · Page 1 of/u);
        const reported = await reader.waitForMessage("locationChanged", (message) => message.resourceHref === spine[3].href && message.charOffset >= 0);
        expect(reported.payload.charOffset).toBeGreaterThanOrEqual(0);
    });

    test("setLocator accepts a legacy absolute URL", async ({ reader }) => {
        await reader.call("setLocator", `https://old-host.invalid/books/${spine[2].href}`, 0, -1);

        await expect(reader.location()).toHaveText(/^Chapter Two · /u);
    });

    test("setLocator falls back to the current chapter for an unknown book position", async ({ reader }) => {
        await reader.call("setLocator", spine[1].href, 1, -1);
        await expect(reader.location()).toHaveText(/^Chapter One · Page 2 of/u);

        await reader.call("setLocator", "OEBPS/Text/not-in-this-book.xhtml", 7, 900);
        await expect(reader.location()).toHaveText(/^Chapter One · Page 1 of/u);

        await reader.call("setLocator", "not a url at all", 0, -1);
        await reader.call("setLocator", "", 0, -1);
        await expect(reader.location()).toHaveText(/^Chapter One · Page 1 of/u);
    });

    test("safe-area insets are applied and repeated ones ignored", async ({ reader }) => {
        await reader.call("setSafeAreaInsets", 24, 16);
        await reader.call("setSafeAreaInsets", 24, 16);
        await reader.call("setSafeAreaInsets", "junk", -5);

        expect(await reader.frame.locator("html").evaluate((root) => root.style.getPropertyValue("--reader-safe-area-inset-top"))).toBe("0px");
    });

    test("resizing the window re-paginates", async ({ reader }) => {
        await reader.call("setLocator", spine[1].href, 0, -1);
        const before = await reader.location().textContent();

        // Shorter, not narrower: ReadiumCSS caps the line length, so width alone may not change the count.
        await reader.page.setViewportSize({ width: 1000, height: 400 });

        await expect(reader.location()).not.toHaveText(before);
    });
});

test.describe("selecting text", () => {
    test.beforeEach(async ({ reader }) => {
        await reader.open();
        await reader.load();
        await reader.call("setLocator", spine[1].href, 0, -1);
    });

    test("offers a lookup for the selection and hands it to the app", async ({ reader }) => {
        await reader.frame.locator("section#chapter-1 p").first().evaluate((paragraph) => {
            const range = paragraph.ownerDocument.createRange();
            const text = paragraph.firstChild;
            range.setStart(text, 0);
            range.setEnd(text, "Chapter 1, paragraph 1. The quick brown fox jumps over".length);
            const selection = paragraph.ownerDocument.defaultView.getSelection();
            selection.removeAllRanges();
            selection.addRange(range);
        });

        const button = reader.page.locator("#lookup-button");
        await expect(button).toBeVisible();
        await expect(button).toHaveText('Look up "Chapter 1, paragraph 1. …"');
        const info = await reader.call("getSelectionInfo");
        expect(info.text).toBe("Chapter 1, paragraph 1. The quick brown fox jumps over");
        expect(info.right).toBeGreaterThan(info.left);

        // The click that ends a selection doesn't turn the page. (A real press elsewhere clears the
        // selection before its click arrives, so only the click event itself is sent.)
        await reader.frame.locator("body").evaluate((body) => {
            const width = body.ownerDocument.documentElement.clientWidth;
            body.dispatchEvent(new MouseEvent("click", { bubbles: true, clientX: width * 0.95, clientY: 200 }));
        });
        await expect(reader.location()).toHaveText(/Page 1 of/u);

        await button.click();
        const lookup = await reader.waitForMessage("dictionaryLookupRequested");
        expect(lookup.payload.text).toBe(info.text);
        await expect(button).toBeHidden();
    });

    test("clearSelection removes the selection and the button", async ({ reader }) => {
        await reader.frame.locator("section#chapter-1 h1").selectText();
        await expect(reader.page.locator("#lookup-button")).toBeVisible();

        await reader.call("clearSelection");

        await expect(reader.page.locator("#lookup-button")).toBeHidden();
        expect(await reader.call("getSelectionInfo")).toBeNull();
    });

    test("the lookup button with nothing pending just hides", async ({ reader }) => {
        await reader.page.locator("#lookup-button").evaluate((button) => {
            button.hidden = false;
            button.click();
        });

        await expect(reader.page.locator("#lookup-button")).toBeHidden();
        expect(reader.messages.some((message) => message.type === "dictionaryLookupRequested")).toBe(false);
    });
});
