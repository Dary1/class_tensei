function test_quake()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5, items = { "self" } }
  local e = W:enemy{ type = "dummy", x = 6, y = 5 }
  W:cast(me)
  expect.lt(e.hp, e.max_hp)
  W:fire(me, "on_kill", e)
  expect.no_error(W)
end
