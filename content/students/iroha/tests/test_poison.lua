function test_poison()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5, items = { "self" } }
  local e = W:enemy{ type = "dummy", x = 6, y = 5 }
  W:cast(me)
  W:run(2)
  expect.lt(e.hp, e.max_hp)
  expect.has(e, "dot")
end

function test_poison_on_attack()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5, items = { "self" } }
  local e = W:enemy{ type = "dummy", x = 6, y = 5 }
  W:fire(me, "on_attack", e)
  expect.has(e, "dot")
end
