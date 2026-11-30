-- スキル: 射程の中の敵にダメージが入る
function test_skill_hits_most_advanced()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5 }
  local near = W:enemy{ type = "dummy", x = 6, y = 5 }
  W:cast(me)
  W:run(0.5)
  expect.lt(near.hp, near.max_hp, "ダメージが入っていない")
  expect.no_error(W)
end

-- 敵がいないときにスキルを使ってもエラーにならない
function test_skill_without_enemy()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5 }
  W:cast(me)
  W:run(0.5)
  expect.no_error(W)
end

-- アイテム: 敵をたおすと攻撃が上がる
function test_item_buff_on_kill()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5, items = { "self" } }
  local e = W:enemy{ type = "dummy", x = 6, y = 5 }
  W:fire(me, "on_kill", e)
  expect.has(me, "buff")
  expect.no_error(W)
end
