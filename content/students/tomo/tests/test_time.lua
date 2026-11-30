function test_cut_runs()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5, items = { "self" } }
  W:ally{ template = "test_dps", x = 7, y = 7 }
  W:cast(me)
  W:fire(me, "on_skill")
  expect.no_error(W)
end
