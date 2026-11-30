function test_regen_cast()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5, items = { "self" } }
  local a = W:ally{ template = "test_tank", x = 6, y = 5 }
  W:cast(me)
  expect.has(a, "hot")
  W:fire(me, "on_timer")
  expect.no_error(W)
end
