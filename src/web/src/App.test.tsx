import { screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import userEvent from "@testing-library/user-event";
import { installInstance, renderAt } from "@/shared/testing";
import { App } from "./App";

afterEach(() => vi.unstubAllGlobals());

describe("the first paint", () => {
  // `docs/human-interface.md`: loading is a designed state, not a blank page.
  it("says what it is waiting for while it asks who the browser is", async () => {
    vi.stubGlobal("fetch", vi.fn(() => new Promise<Response>(() => undefined)));

    renderAt("/", <App />);

    expect(await screen.findByRole("status")).toHaveTextContent("Checking your session");
    expect(screen.getByRole("main")).toHaveAttribute("aria-busy");
  });
});

it("keeps the OAuth request in this tab during password recovery", async () => {
  installInstance({ "GET /api/me": { status: 401 } });
  const user = userEvent.setup();
  renderAt("/mcp-sign-in?client_id=fixture&state=state1", <App />);
  await user.click(await screen.findByRole("link", { name: "Forgot your password?" }));
  expect(screen.getByRole("link", { name: "Back to sign in" }))
    .toHaveAttribute("href", "/mcp-sign-in?client_id=fixture&state=state1");
});
