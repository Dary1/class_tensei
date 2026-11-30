function test_barrier_on_ally()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5, items = { "self" } }
  local tank = W:ally{ template = "test_tank", x = 6, y = 5 }
  W:cast(me)
  expect.has(tank, "shield")
  W:fire(me, "on_revive")
  expect.has(me, "shield")
end
