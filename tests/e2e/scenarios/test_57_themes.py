"""Scenario 57: themes (Settings › Appearance).

- Every theme is a card on Settings › Appearance, drawn in that theme. One picked is saved and the page is drawn in it at
  once; a page opened after is drawn in it from Gitberth's first answer, the sign-in page too.
- Match my device: Light by day and the night theme by night, as the browser's own setting has it, following it as it
  changes; a page opened while the browser is set to light is light from the start.

Left to the unit tests (ThemeTests): every theme's colours and their contrast, the setting's checks, the picker's cards.
"""
from e2e.wait import until


def shown(page):
    return page.evaluate("document.documentElement.getAttribute('data-theme')")


def pick(page, theme, group=0):
    page.locator(".gb-themes").nth(group).locator(f".gb-theme[data-theme-id='{theme}']").click()


def back_to_dark(gitberth, page):
    gitberth.open(page, "/settings")
    page.locator(".gb-theme").first.wait_for()
    one = page.locator(".gb-seg-btn", has_text="One theme")
    if one.get_attribute("aria-checked") != "true":
        one.click()
    pick(page, "dark")
    until(lambda: shown(page) == "dark", 10, "the page drawn in Dark again")


def test_a_picked_theme_is_kept_and_every_page_is_drawn_in_it_from_the_first_answer(page, gitberth, browser):
    gitberth.open(page, "/settings")
    cards = page.locator(".gb-theme")
    cards.first.wait_for()
    assert [c.get_attribute("data-theme-id") for c in cards.all()] == \
        ["dark", "dim", "graphite", "contrast", "uplink-dark", "light", "uplink-light"]
    for card in cards.all():
        assert card.locator(".gb-theme-preview").get_attribute("data-theme") == card.get_attribute("data-theme-id")
    assert shown(page) == "dark"
    try:
        pick(page, "uplink-light")
        until(lambda: shown(page) == "uplink-light", 10, "the page drawn in Uplink light")
        assert page.locator(".gb-theme[data-theme-id='uplink-light']").get_attribute("aria-pressed") == "true"
        assert page.evaluate("getComputedStyle(document.body).backgroundColor") == "rgb(244, 245, 246)"
        # The server's first answer has it: no page is drawn dark first.
        html = page.request.get(gitberth.url("/apps")).text()
        assert 'data-theme="uplink-light"' in html and '<meta name="color-scheme" content="light"' in html, html[:600]
        gitberth.open(page, "/apps")
        assert shown(page) == "uplink-light"
        signed_out = browser.new_context()
        try:
            login = signed_out.new_page()
            login.goto(gitberth.url("/login"))
            assert login.evaluate("document.documentElement.getAttribute('data-theme')") == "uplink-light"
        finally:
            signed_out.close()
    finally:
        back_to_dark(gitberth, page)


def test_match_my_device_follows_the_browsers_own_setting(page, gitberth):
    page.emulate_media(color_scheme="dark")
    gitberth.open(page, "/settings")
    page.locator(".gb-theme").first.wait_for()
    try:
        page.locator(".gb-seg-btn", has_text="Match my device").click()
        until(lambda: page.evaluate("document.documentElement.hasAttribute('data-theme-day')"), 10, "Match my device on")
        assert page.locator(".gb-themes").count() == 2
        assert shown(page) == "dark"
        pick(page, "graphite", group=1)
        until(lambda: shown(page) == "graphite", 10, "the page drawn in Graphite, the night theme")
        page.emulate_media(color_scheme="light")
        until(lambda: shown(page) == "light", 10, "the page drawn in Light once the browser is set to light")
        html = page.request.get(gitberth.url("/apps")).text()
        assert 'data-theme-day="light"' in html and 'data-theme-night="graphite"' in html, html[:600]
        gitberth.open(page, "/apps")
        assert shown(page) == "light"   # picked before the page is drawn
        page.emulate_media(color_scheme="dark")
        until(lambda: shown(page) == "graphite", 10, "the page drawn in Graphite again")
    finally:
        page.emulate_media(color_scheme="dark")
        back_to_dark(gitberth, page)
