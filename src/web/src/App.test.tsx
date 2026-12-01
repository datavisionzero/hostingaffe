import { screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import userEvent from "@testing-library/user-event";
import { useLocation } from "react-router";
import { aUser, installInstance, renderAt } from "@/shared/testing";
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

function Address() {
  const { pathname, search, hash } = useLocation();
  return <output aria-label="Address">{pathname + search + hash}</output>;
}

it("returns to the shared screen with its query and fragment after signing in", async () => {
  let signedIn = false;
  installInstance({
    "GET /api/me": () => signedIn ? aUser : { status: 401 },
    "POST /api/session": () => { signedIn = true; return { status: 204 }; },
    "GET /api/pages": [],
  });
  const user = userEvent.setup();
  const address = "/pages?q=restore#runbooks";
  renderAt(address, <><App /><Address /></>);
  await user.type(await screen.findByLabelText("Email"), aUser.email);
  await user.type(screen.getByLabelText("Password"), "fixture password");
  await user.click(screen.getByRole("button", { name: "Sign in" }));
  expect(await screen.findByRole("heading", { name: "Pages" })).toBeInTheDocument();
  expect(screen.getByLabelText("Address")).toHaveTextContent(address);
});

it.each(["server error", "network error"])("keeps the session and lets the user retry sign-out after a %s", async (failure) => {
  let attempts = 0;
  installInstance({
    "GET /api/me": aUser,
    "GET /api/pages": [],
    "DELETE /api/session": () => {
      if (++attempts > 1) return { status: 204 };
      if (failure === "network error") throw new TypeError("Connection lost");
      return { status: 500 };
    },
  });
  const user = userEvent.setup();
  renderAt("/pages", <App />);
  await user.click(await screen.findByRole("button", { name: "Account: maintainer" }));
  await user.click(await screen.findByRole("menuitem", { name: "Sign out" }));
  expect(await screen.findByRole("alert")).toHaveTextContent("The instance did not confirm sign-out.");
  expect(screen.getByRole("heading", { name: "Pages" })).toBeInTheDocument();
  await user.click(screen.getByRole("button", { name: "Try again" }));
  expect(await screen.findByRole("heading", { name: "Sign in" })).toBeInTheDocument();
  expect(attempts).toBe(2);
});
