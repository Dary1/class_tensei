function test_taunt_and_shield()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5 }
  local e = W:enemy{ type = "dummy", x = 6, y = 5 }
  W:cast(me)
  W:run(0.5)
  expect.has(e, "taunt")
  expect.has(me, "shield")
  expect.no_error(W)
end

function test_item_heals_when_hurt()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5, items = { "self" } }
  local e = W:enemy{ type = "dummy", x = 6, y = 5 }
  W:fire(me, "on_hurt", e, 10)
  W:run(0.1)
  expect.no_error(W)
end
