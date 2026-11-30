function test_weaken_ranged()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5, items = { "self" } }
  local e = W:enemy{ type = "dummy", x = 6, y = 5 }
  W:cast(me)
  expect.has(e, "weaken")
  W:fire(me, "on_hurt", e, 5)
  expect.no_error(W)
end
