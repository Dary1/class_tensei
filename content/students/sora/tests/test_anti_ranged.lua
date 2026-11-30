function test_targets_ranged_only()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5 }
  local e = W:enemy{ type = "dummy", x = 6, y = 5 }
  W:cast(me)
  expect.eq(e.hp, e.max_hp, "遠距離でない敵はねらわない")
  expect.no_error(W)
end
