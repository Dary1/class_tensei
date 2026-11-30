function test_breath()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5, facing = 90, items = { "self" } }
  local e = W:enemy{ type = "dummy", x = 7, y = 5 }
  W:cast(me)
  expect.lt(e.hp, e.max_hp)
  W:fire(me, "on_attack", e)
  expect.no_error(W)
end
