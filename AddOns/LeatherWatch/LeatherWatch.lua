local ah = C_AuctionHouse
local panel = CreateFrame("Frame", "LeatherWatchPanel", UIParent, "BackdropTemplate")
panel:SetSize(410, 570)
panel:SetFrameStrata("DIALOG")
panel:SetClampedToScreen(true)
panel:EnableMouse(true)
panel:SetBackdrop({bgFile="Interface\\Buttons\\WHITE8X8", edgeFile="Interface\\Buttons\\WHITE8X8", edgeSize=1})
panel:SetBackdropColor(.04, .065, .105, .98)
panel:SetBackdropBorderColor(.63, .49, .26)
panel:Hide()

local controls = {}
local function place(widget, x, y, w, h)
    widget:SetPoint("TOPLEFT", x, -y)
    widget:SetSize(w, h)
    return widget
end
local function label(x,y,w,text,font,align,parent)
    local f = place((parent or panel):CreateFontString(nil,"OVERLAY",font or "GameFontHighlight"), x,y,w,22)
    f:SetJustifyH(align or "LEFT")
    f:SetWordWrap(false)
    f:SetText(text)
    return f
end
local function control(kind,template,x,y,w,h)
    local widget = place(CreateFrame(kind,nil,panel,template),x,y,w,h)
    controls[#controls+1] = widget
    return widget
end
local function button(x,y,w,text)
    local b = control("Button","UIPanelButtonTemplate",x,y,w,26)
    b:SetText(text)
    return b
end
local function input(x,y,w,digits)
    local f = control("EditBox","InputBoxTemplate",x,y,w,24)
    f:SetAutoFocus(false)
    f:SetNumeric(digits ~= nil)
    f:SetMaxLetters(digits or 32)
    f:SetScript("OnEnterPressed", f.ClearFocus)
    f:SetScript("OnEscapePressed", f.ClearFocus)
    return f
end
local function coins(y)
    local fields = {input(108,y,78,7),input(224,y,48,2),input(312,y,48,2)}
    for i,x in ipairs({192,278,366}) do
        label(x,y,26,({"|cffffd351金|r","|cffdedeea银|r","|cffff9955铜|r"})[i])
    end
    return fields
end
local function setCoins(fields, value)
    fields[1]:SetText(tostring(math.floor(value / 10000)))
    fields[2]:SetText(tostring(math.floor(value / 100) % 100))
    fields[3]:SetText(tostring(value % 100))
end
local function amount(fields)
    for _,f in ipairs(fields) do if not f:GetText():match("^%d+$") then return end end
    local g,s,c = fields[1]:GetNumber(),fields[2]:GetNumber(),fields[3]:GetNumber()
    if g < 0 or s < 0 or s > 99 or c < 0 or c > 99 then return end
    return g*10000 + s*100 + c
end
local function money(v)
    if not v then return "—" end
    local g,s,c = math.floor(v/10000),math.floor(v/100)%100,v%100
    return (g>0 and g.."金" or "")..((s>0 or g>0) and s.."银" or "")..c.."铜"
end

label(14,9,92,"杂货采购","GameFontNormalLarge")
local windowBind = button(108,7,118,"绑定呼出键")
windowBind:RegisterForClicks("LeftButtonUp","RightButtonUp")
local balance = label(230,9,166,"","GameFontHighlight","RIGHT")
-- The toggle must stay clickable while the purchase panel is hidden.
local toggle = CreateFrame("Button","LeatherWatchToggleKey",UIParent,"UIPanelButtonTemplate")
toggle:SetSize(108,26)
toggle:SetFrameStrata("DIALOG")
toggle:SetClampedToScreen(true)
toggle:RegisterForClicks("LeftButtonUp")
toggle:Hide()
local category = button(14,40,118,"当前分类")
local favorites = button(138,40,118,"我的收藏")
local reload = button(262,40,134,"同步列表")
label(14,76,44,"筛选","GameFontNormal")
local filter = input(63,75,160)
local prev = button(233,74,44,"<")
local pages = label(278,76,70,"",nil,"CENTER")
local nextPage = button(352,74,44,">")
local columns = label(15,103,380,"","GameFontNormalSmall")
local priceHead = label(197,103,130,"","GameFontNormalSmall","RIGHT")
local qtyHead = label(328,103,64,"","GameFontNormalSmall","RIGHT")
local rows, pageSize = {}, 6
for i=1,pageSize do
    local row = control("Button",nil,12,126+(i-1)*24,386,24)
    row.bg = row:CreateTexture(nil,"BACKGROUND")
    row.bg:SetAllPoints()
    row:SetHighlightTexture("Interface\\QuestFrame\\UI-QuestTitleHighlight")
    row.name = label(5,1,178,"",nil,nil,row)
    row.price = label(185,1,130,"",nil,"RIGHT",row)
    row.count = label(316,1,64,"",nil,"RIGHT",row)
    rows[i] = row
end
local empty = label(12,182,386,"",nil,"CENTER")
local chosen = label(14,279,382,"","GameFontNormalLarge")
label(14,314,92,"单价低于")
local limit = coins(313)
label(14,346,92,"背包保留")
local reserve = coins(345)
label(14,378,92,"每次购买")
local count = input(108,377,78,6)
label(192,378,22,"件","GameFontHighlightSmall")
local bind = button(214,376,122,"绑定热键")
local clear = button(340,376,56,"清除")
local save = button(14,412,124,"加入收藏")
local remove = button(143,412,118,"删除收藏")
local saveReserve = button(266,412,130,"保存保留金")
local status = label(14,445,382,"","GameFontNormal")
local quoteLine = label(14,467,382,"","GameFontHighlightSmall")
local test = button(14,499,124,"仅查价")
local buy = button(143,499,253,"一键购买")

local db, selected, phase, order, deadline, deleteUntil
local waitLabel = label(14,534,154,"","GameFontNormal")
local waitSlider = place(CreateFrame("Slider",nil,panel),170,534,222,22)
waitSlider:SetOrientation("HORIZONTAL")
waitSlider:SetMinMaxValues(0,10)
waitSlider:SetValueStep(1)
waitSlider:SetObeyStepOnDrag(true)
local track = waitSlider:CreateTexture(nil,"BACKGROUND")
track:SetPoint("CENTER")
track:SetSize(222,4)
track:SetColorTexture(.63,.49,.26,1)
waitSlider:SetThumbTexture("Interface\\Buttons\\UI-SliderBar-Button-Horizontal")
local function setWait(seconds)
    seconds = math.max(0,math.min(10,math.floor((tonumber(seconds) or 10)+.5)))
    db.receiptWait = seconds
    waitLabel:SetText(seconds==0 and "回执  0 秒（不等）" or "回执最多等 "..seconds.." 秒")
end
waitSlider:SetScript("OnValueChanged",function(_,value) if db then setWait(value) end end)
local capturing,pressed,combo,installed,windowInstalled
local shortcut=CreateFrame("Button","LeatherWatchBuyKey",panel)
shortcut:RegisterForClicks("AnyUp")
local capture=CreateFrame("Button",nil,panel)
capture:SetAllPoints()
capture:SetFrameStrata("FULLSCREEN_DIALOG")
capture:EnableKeyboard(true)
capture:EnableMouse(true)
capture:Hide()
local function focus()
    if GetCurrentKeyBoardFocus then return GetCurrentKeyBoardFocus() end
    for _,field in ipairs(controls) do
        if field.HasFocus and field:HasFocus() then return field end
    end
end
local function applyBinding()
    if InCombatLockdown() then return end
    if installed then
        ClearOverrideBindings(shortcut)
        installed=nil
    end
    if windowInstalled then
        ClearOverrideBindings(toggle)
        windowInstalled=nil
    end
    if phase and not capturing and db.windowKey then
        SetOverrideBindingClick(toggle,true,db.windowKey,"LeatherWatchToggleKey","LeftButton")
        windowInstalled=db.windowKey
    end
    if phase and panel:IsVisible() and not capturing and db.hotkey and db.hotkey~=db.windowKey then
        SetOverrideBindingClick(shortcut,true,db.hotkey,"LeatherWatchBuyKey","LeftButton")
        installed=db.hotkey
    end
end
local function keyLabel()
    if capturing then return end
    windowBind:SetText(db.windowKey and ("呼出 "..db.windowKey:gsub("BUTTON","鼠标")) or "绑定呼出键")
    bind:SetText(db.hotkey and db.hotkey:gsub("BUTTON","鼠标") or "绑定热键")
    clear:SetEnabled(phase=="idle" and db.hotkey~=nil)
end
local function finishCapture(message)
    capturing,pressed,combo=nil,nil,nil
    capture:Hide()
    keyLabel()
    applyBinding()
    if message then status:SetText(message) end
end
local function startCapture(target)
    if phase~="idle" then return end
    if InCombatLockdown() then status:SetText("战斗中不能修改热键") return end
    local field=focus()
    if field then field:ClearFocus() end
    capturing=target
    applyBinding()
    local widget=target=="windowKey" and windowBind or bind
    widget:SetText("请按热键")
    status:SetText(target=="windowKey" and "按窗口呼出键或鼠标侧键，Esc 取消" or "按购买热键或鼠标侧键，Esc 取消")
    capture:Show()
end
bind:SetScript("OnClick",function() startCapture("hotkey") end)
windowBind:SetScript("OnClick",function(_,mouse)
    if mouse~="RightButton" then startCapture("windowKey") return end
    if phase~="idle" or InCombatLockdown() then return end
    db.windowKey=nil
    finishCapture("已清除呼出键")
end)
clear:SetScript("OnClick",function()
    if phase~="idle" or InCombatLockdown() then return end
    db.hotkey=nil
    finishCapture("已清除购买热键")
end)
local function keyDown(_,key)
    if not capturing then return end
    if key=="ESCAPE" then finishCapture("已取消绑定") return end
    if pressed or key:match("^[LR]SHIFT$") or key:match("^[LR]CTRL$") or key:match("^[LR]ALT$") or key=="UNKNOWN" then return end
    pressed=key
    combo=(IsAltKeyDown() and "ALT-" or "")..(IsControlKeyDown() and "CTRL-" or "")
        ..(IsShiftKeyDown() and "SHIFT-" or "")..key
end
local function keyUp(_,key)
    if not capturing or not pressed or key~=pressed then return end
    if InCombatLockdown() then finishCapture("战斗中已取消绑定") return end
    local window=capturing=="windowKey"
    if combo==db[window and "hotkey" or "windowKey"] then
        finishCapture("呼出键和购买热键不能相同")
        return
    end
    db[capturing]=combo
    finishCapture(window and "呼出键已保存，再按收起，右键清除绑定" or "购买热键已保存，仅拍卖行内生效")
end
capture:SetScript("OnKeyDown",keyDown)
capture:SetScript("OnKeyUp",keyUp)
capture:SetScript("OnMouseDown",function(self,b)
    if b=="Button4" or b=="Button5" then keyDown(self,b:upper())
    else finishCapture("已取消绑定") end
end)
capture:SetScript("OnMouseUp",function(self,b) keyUp(self,b:upper()) end)
local browse, list, page, starred = {}, {}, 1, false
local retryAt, retries
local function wallet()
    balance:SetText("余额  "..money(GetMoney()))
end
local function purchaseLabel()
    local qty=count:GetNumber() or 0
    buy:SetText(selected and ("买入 "..selected.name.." × "..qty) or "一键购买")
end
count:SetScript("OnTextChanged",purchaseLabel)
local function render()
    keyLabel()
    purchaseLabel()
    list = {}
    local query = filter:GetText() or ""
    local function add(entry)
        if entry.name:find(query,1,true) then list[#list+1] = entry end
    end
    if starred then
        for _,entry in pairs(db.items) do add(entry) end
        table.sort(list,function(a,b) return a.name < b.name end)
    else
        for _,entry in ipairs(browse) do add(entry) end
    end
    local n = math.max(1,math.ceil(#list/pageSize))
    page = math.max(1,math.min(page,n))
    pages:SetText(page.." / "..n)
    local idle = phase == "idle"
    prev:SetEnabled(idle and page>1)
    nextPage:SetEnabled(idle and page<n)
    if starred then
        favorites:LockHighlight()
        category:UnlockHighlight()
    else
        category:LockHighlight()
        favorites:UnlockHighlight()
    end
    local more = not starred and ah.HasFullBrowseResults and not ah.HasFullBrowseResults()
    reload:SetText(more and "加载更多" or "同步列表")
    reload:SetEnabled(idle and not starred)
    priceHead:SetText(starred and "限价" or "最低价")
    qtyHead:SetText(starred and "每次" or "在售")
    columns:SetText(("商品  ·  %d 项"):format(#list))
    empty:SetText(#list>0 and "" or query~="" and "没有匹配项，请更换关键词" or
        starred and "在当前分类选中商品后，点击加入收藏" or "请在左侧选择杂货分类或搜索商品")
    for i,row in ipairs(rows) do
        local e = list[(page-1)*pageSize+i]
        row.entry = e
        if e then
            row.bg:SetColorTexture(.22,.48,.68,selected and selected.id==e.id and .62 or i%2==1 and .14 or .05)
            row.name:SetText((db.items[e.id] and "|cffffd351★|r " or "")..e.name)
            row.price:SetText(money(starred and e.cap or e.price))
            row.count:SetText(tostring(starred and e.qty or e.stock or "—"))
            row:Show()
        else
            row:Hide()
        end
    end
    local saved = selected and db.items[selected.id]
    save:SetText(saved and "保存修改" or "加入收藏")
    remove:SetText(deleteUntil and "确认删除" or "删除收藏")
    remove:SetEnabled(idle and saved~=nil)
    for _,b in ipairs({save,test,buy}) do b:SetEnabled(idle and selected~=nil) end
end
-- A new table per publication lets the reader reject a sample spanning two orders.
-- Counts are per item and auction visit. A price check is never a purchase.
local totals = {}
LeatherWatchStats = {item=0}
local function publishStats()
    if not selected then LeatherWatchStats = {item=0} return end
    local t = totals[selected.id] or {}
    LeatherWatchStats = {
        item=selected.id,name=selected.name,requests=t.requests or 0,orders=t.orders or 0,
        quantity=t.quantity or 0,spent=t.spent or 0,failed=t.failed or 0,
        skipped=t.skipped or 0,unknown=t.unknown or 0,
        unpriced=t.unpriced or 0,unpricedQty=t.unpricedQty or 0,
        pending=phase=="pending" and 1 or 0,
    }
end
local function account(result,entry)
    entry = entry or order
    if not entry or entry.testing then return end
    local t = totals[entry.id] or {}
    totals[entry.id] = t
    t[result] = (t[result] or 0) + 1
    if result=="orders" then
        t.quantity = (t.quantity or 0) + entry.qty
        t.spent = (t.spent or 0) + entry.total
    end
    publishStats()
end
local function state(value,message,seconds,outcome)
    phase = value
    if outcome then account(outcome) end
    deadline = seconds and GetTime()+seconds
    status:SetText(message)
    for _,widget in ipairs(controls) do widget:SetEnabled(phase=="idle") end
    waitSlider:EnableMouse(phase=="idle")
    wallet()
    render()
end
-- A receipt carries no order id. For identical items and quantities we can
-- count successes even when the exact price of each success is unknowable.
local outstanding
local function joinBatch()
    if order.joined then return end
    order.joined=true
    if not outstanding then
        outstanding={entry=order,count=0,highest=0,sum=0,unpriced=0}
    end
    local b,e=outstanding,outstanding.entry
    if e.id~=order.id or e.qty~=order.qty then b.mixed=true end
    if e.total~=order.total then b.differentPrices=true end
    b.count=b.count+1
    b.highest=math.max(b.highest,order.total)
    b.sum=b.sum+order.total
end
local function releaseOrder(message)
    joinBatch()
    state("idle",message,nil,"unknown")
end
local function receipt(success)
    local b=outstanding
    if not b then
        if phase=="pending" and success then
            state("idle","购买成功  "..order.name.." × "..order.qty,nil,"orders")
        elseif not success and (phase=="pending" or phase=="request") then
            state("idle","购买失败",nil,"failed")
        end
        return
    end
    if phase=="pending" then joinBatch() end
    b.count=b.count-1
    local last=b.count==0
    local finishing=last and phase=="pending"
    if last then outstanding=nil end
    if b.mixed then
        if finishing then state("idle","多笔回执重叠，请核对成交",nil,"unknown") end
        return
    end
    local e=b.entry
    local t=totals[e.id]
    -- Old readers treat unpriced successes as unknown, never as a guessed cost.
    if not finishing then t.unknown=t.unknown-1 end
    if not b.differentPrices then
        b.sum=b.sum-e.total
    elseif not success then
        b.hasFailure=true
    end
    if success and b.differentPrices then
        b.unpriced=b.unpriced+1
        t.unknown=t.unknown+1
        t.unpriced=(t.unpriced or 0)+1
        t.unpricedQty=(t.unpricedQty or 0)+e.qty
        if last and not b.hasFailure then
            -- All remaining quotes succeeded, so their sum is exact.
            t.unknown=t.unknown-b.unpriced
            t.unpriced=t.unpriced-b.unpriced
            t.unpricedQty=t.unpricedQty-b.unpriced*e.qty
            t.orders=(t.orders or 0)+b.unpriced
            t.quantity=(t.quantity or 0)+b.unpriced*e.qty
            t.spent=(t.spent or 0)+b.sum
        end
    elseif success then
        t.orders=(t.orders or 0)+1
        t.quantity=(t.quantity or 0)+e.qty
        t.spent=(t.spent or 0)+e.total
    else
        t.failed=(t.failed or 0)+1
    end
    local message=success and ("购买成功  "..e.name.." × "..e.qty) or "购买失败"
    if finishing then state("idle",message)
    elseif phase=="idle" then status:SetText(message) end
    publishStats()
end
local function selectItem(e)
    selected,deleteUntil = e,nil
    publishStats()
    local saved = e and db.items[e.id]
    chosen:SetText(e and e.name.."   |cff93bada#"..e.id.."|r" or "请选择商品")
    setCoins(limit,saved and saved.cap or 0)
    count:SetText(tostring(saved and saved.qty or 1))
    quoteLine:SetText("")
    status:SetText(saved and "已载入收藏设置" or "设置限价和数量后可加入收藏")
    render()
end
local function sync()
    local pending,seen = false,{}
    browse = {}
    for _,result in ipairs(ah.GetBrowseResults() or {}) do
        local key = result.itemKey
        local id = key and key.itemID
        if id and id>0 and not seen[id] then
            local info = ah.GetItemKeyInfo(key)
            if not info or not info.itemName or info.itemName=="" then
                pending = true
            elseif info.isCommodity then
                seen[id] = true
                browse[#browse+1] = {id=id,name=info.itemName,price=result.minPrice,stock=result.totalQuantity}
            end
        end
    end
    retryAt = pending and retries>0 and GetTime()+.5 or nil
    render()
end
local function refresh()
    retries = 6
    sync()
end
local function switch(showSaved)
    starred,page,deleteUntil = showSaved,1,nil
    filter:SetText("")
    if starred then render() else refresh() end
end
category:SetScript("OnClick",function() switch(false) end)
favorites:SetScript("OnClick",function() switch(true) end)
reload:SetScript("OnClick",function()
    refresh()
    if ah.HasFullBrowseResults and not ah.HasFullBrowseResults()
        and ah.RequestMoreBrowseResults and ah.IsThrottledMessageSystemReady() then
        ah.RequestMoreBrowseResults()
    end
end)
filter:SetScript("OnTextChanged",function()
    if db and phase then page=1 render() end
end)
local function turn(delta)
    if phase=="idle" then page=page+delta render() end
end
prev:SetScript("OnClick",function() turn(-1) end)
nextPage:SetScript("OnClick",function() turn(1) end)
panel:EnableMouseWheel(true)
panel:SetScript("OnMouseWheel",function(_,delta) turn(-delta) end)
for _,row in ipairs(rows) do
    row:SetScript("OnClick",function(self)
        if phase=="idle" and self.entry then selectItem(self.entry) end
    end)
end

local function settings()
    local cap,keep,qty = amount(limit),amount(reserve),count:GetNumber()
    if not selected then status:SetText("请先选择商品")
    elseif not cap or cap<1 then status:SetText("请输入大于 0 的限价")
    elseif not keep then status:SetText("请检查背包保留金额")
    elseif qty<1 or qty~=math.floor(qty) then status:SetText("数量至少为 1 件")
    else
        return {id=selected.id,name=selected.name,cap=cap,qty=qty},keep
    end
end
saveReserve:SetScript("OnClick",function()
    local keep = amount(reserve)
    if not keep then status:SetText("请检查保留金额") return end
    db.keep = keep
    status:SetText("本角色始终保留 "..money(keep))
end)
save:SetScript("OnClick",function()
    local entry,keep = settings()
    if not entry then return end
    db.items[entry.id],db.keep,db.last = entry,keep,entry.id
    deleteUntil = nil
    render()
    status:SetText("已保存收藏和本角色保留金")
end)
remove:SetScript("OnClick",function()
    if not selected or not db.items[selected.id] then return end
    if not deleteUntil or GetTime()>=deleteUntil then
        deleteUntil=GetTime()+4
        render()
        return
    end
    db.items[selected.id]=nil
    if db.last==selected.id then db.last=nil end
    selectItem(nil)
    status:SetText("已删除收藏，保留金不变")
end)

local function request(testing)
    if phase~="idle" or capturing then return end
    local entry,keep = settings()
    if not entry then return end
    if not testing and keep~=db.keep then
        status:SetText("请先保存修改后的保留金")
        return
    end
    if not testing and GetMoney()-keep<entry.qty then
        status:SetText("扣除保留金后余额不足")
        return
    end
    order,deleteUntil = entry,nil
    order.keep,order.testing = keep,testing
    -- Issue the quote directly from the click before changing any widgets.
    phase,deadline = "request",GetTime()+6
    account("requests")
    ah.StartCommoditiesPurchase(entry.id,entry.qty)
    if phase=="request" then
        quoteLine:SetText(entry.name.." × "..entry.qty)
        state("request",testing and "正在查价，不会成交" or "正在获取购买报价",6)
    end
end
buy:SetScript("OnClick",function() request(false) end)
shortcut:SetScript("OnClick",function()
    if phase~="idle" or not installed or capturing or not panel:IsVisible()
        or not selected or InCombatLockdown() or focus() then return end
    request(false)
end)
test:SetScript("OnClick",function() request(true) end)

local function cancel(message,outcome)
    state("idle",message,nil,outcome or "failed")
    ah.CancelCommoditiesPurchase()
end
local function quote(unit,total)
    if GetTime()>=deadline or not unit or not total or unit<=0 or total<order.qty then
        cancel("报价无效或过期")
        return
    end
    quoteLine:SetText(("%d 件 · 报价 %s / 件 · 合计 %s"):format(order.qty,money(unit),money(total)))
    if order.testing then cancel("查价结束，未购买") return end
    if unit>=order.cap or math.ceil(total/order.qty)>=order.cap then
        cancel("报价未低于限价，已取消","skipped")
        return
    end
    local reserved = outstanding and outstanding.count*outstanding.highest or 0
    if GetMoney()-total-reserved<order.keep then
        cancel("购买后余额不足保留金额，已取消","skipped")
        return
    end
    order.total=total
    phase="pending"
    publishStats()
    ah.ConfirmCommoditiesPurchase(order.id,order.qty)
    if phase=="pending" then
        if db.receiptWait==0 then releaseOrder("已提交，不等回执")
        else state("pending","已提交，等待成交结果",db.receiptWait) end
    end
end
local function record(event,action)
    LeatherWatchDiagnostic = {
        time=time(),event=event,action=action,phase=phase,
        testing=order and order.testing,combat=InCombatLockdown() and true or false,
        item=order and order.id,quantity=order and order.qty,
    }
end
panel:SetScript("OnUpdate",function()
    if retryAt and GetTime()>=retryAt then retries=retries-1 sync() end
    if deleteUntil and GetTime()>=deleteUntil then deleteUntil=nil render() end
    if not deadline or GetTime()<deadline then return end
    if phase=="pending" then
        releaseOrder("成交结果未知，请先核对邮箱和余额")
    elseif phase=="request" then
        record("TIMEOUT","StartCommoditiesPurchase")
        cancel("未收到购买报价，已停止")
    end
end)

toggle:SetScript("OnClick",function()
    if not phase or capturing or InCombatLockdown() or focus() then return end
    if phase~="idle" then
        status:SetText("请等待本次询价或购买结束后再收起")
        return
    end
    if panel:IsVisible() then
        deleteUntil=nil
        panel:Hide()
        toggle:SetText("呼出采购")
    else
        panel:Show()
        toggle:SetText("收起采购")
        wallet()
        render()
    end
    applyBinding()
end)
local function open()
    if not LeatherWatchDB then
        local cap = tonumber(LeatherWatchLimit) or 820
        if cap<1 or cap>9999 then cap=820 end
        LeatherWatchDB = {keep=0,last=8170,items={
            [8170]={id=8170,name="硬甲皮",qty=1,cap=cap},
        }}
    end
    totals = {}
    db = LeatherWatchDB
    outstanding=nil
    setWait(db.receiptWait)
    waitSlider:SetValue(db.receiptWait)
    panel:ClearAllPoints()
    panel:SetPoint("TOPLEFT",AuctionHouseFrame,"TOPRIGHT",8,-4)
    toggle:ClearAllPoints()
    toggle:SetPoint("BOTTOMRIGHT",AuctionHouseFrame,"TOPRIGHT",-6,3)
    toggle:SetText("收起采购")
    toggle:Show()
    panel:Show()
    setCoins(reserve,db.keep)
    state("idle","")
    selectItem(db.items[db.last])
    switch(false)
    applyBinding()
end
panel:SetScript("OnEvent",function(_,event,first,total)
    if event=="PLAYER_REGEN_ENABLED" then
        applyBinding()
    elseif event=="PLAYER_REGEN_DISABLED" then
        if capturing then finishCapture("战斗中已取消绑定") end
    elseif event=="AUCTION_HOUSE_SHOW" then
        if not phase then open() end
    elseif not phase then return
    elseif event=="AUCTION_HOUSE_CLOSED" then
        local requesting = phase=="request"
        LeatherWatchStats = {item=0}
        phase,deadline,retryAt,deleteUntil,order=nil,nil,nil,nil,nil
        finishCapture()
        panel:Hide()
        toggle:Hide()
        if requesting then ah.CancelCommoditiesPurchase() end
    elseif event=="PLAYER_MONEY" then wallet()
    elseif event=="AUCTION_HOUSE_BROWSE_RESULTS_UPDATED" or event=="AUCTION_HOUSE_BROWSE_RESULTS_ADDED" then
        if not starred and event=="AUCTION_HOUSE_BROWSE_RESULTS_UPDATED" then page=1 end
        refresh()
    elseif (event=="ADDON_ACTION_BLOCKED" or event=="ADDON_ACTION_FORBIDDEN") and first=="LeatherWatch" then
        local action = tostring(total)
        record(event,action)
        if phase=="request" and action:find("StartCommoditiesPurchase",1,true) then
            state("idle","客户端拦截询价，未提交",nil,"failed")
        elseif phase=="pending" and action:find("ConfirmCommoditiesPurchase",1,true) then
            cancel("客户端拦截确认，已停止")
        end
    elseif phase=="request" and event=="COMMODITY_PRICE_UPDATED" then quote(first,total)
    elseif phase=="request" and event=="COMMODITY_PRICE_UNAVAILABLE" then state("idle","数量不足或报价失效",nil,"failed")
    elseif event=="COMMODITY_PURCHASE_FAILED" then receipt(false)
    elseif event=="COMMODITY_PURCHASE_SUCCEEDED" then receipt(true)
    end
end)
for _,event in ipairs({
    "PLAYER_REGEN_ENABLED","PLAYER_REGEN_DISABLED",
    "AUCTION_HOUSE_SHOW","AUCTION_HOUSE_CLOSED","PLAYER_MONEY",
    "AUCTION_HOUSE_BROWSE_RESULTS_UPDATED","AUCTION_HOUSE_BROWSE_RESULTS_ADDED",
    "ADDON_ACTION_BLOCKED","ADDON_ACTION_FORBIDDEN","COMMODITY_PRICE_UPDATED",
    "COMMODITY_PRICE_UNAVAILABLE","COMMODITY_PURCHASE_FAILED","COMMODITY_PURCHASE_SUCCEEDED",
}) do panel:RegisterEvent(event) end
