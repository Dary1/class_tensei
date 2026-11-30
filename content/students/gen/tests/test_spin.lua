function test_spin_hits_around()
  local W = test.world{ map = "test_corner" }
  local me = W:me{ x = 5, y = 5, items = { "self" } }
  local a = W:enemy{ type = "dummy", x = 6, y = 5 }
  local b = W:enemy{ type = "dummy", x = 4, y = 5 }
  W:cast(me)
  expect.lt(a.hp, a.max_hp)
  expect.lt(b.hp, b.max_hp)
  W:fire(me, "on_down")
  expect.no_error(W)
end
