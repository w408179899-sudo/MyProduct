-- Run with Lua 5.1 from the repository root.
local panel,buttons,fields,rows,labels,slider
local shortcut,capture,bound,focused,ctrl,combat,toggle,windowBound
function GetCurrentKeyBoardFocus() return focused end
function IsControlKeyDown() return ctrl end
function IsAltKeyDown() return false end
function IsShiftKeyDown() return false end
function SetOverrideBindingClick(owner,priority,key,target,button)
    assert(not combat and button=="LeftButton" and priority)
    if owner==toggle then
        assert(target=="LeatherWatchToggleKey")
        windowBound=key
        return
    end
    assert(owner==shortcut and target=="LeatherWatchBuyKey")
    bound=key
end
function ClearOverrideBindings(owner)
    if owner==toggle then assert(not combat) windowBound=nil return end
    assert(not combat and owner==shortcut)
    bound=nil
end
local now,cash,full,missing,more=0,191440,false,true,0
local function noop() end
local methods={
    IsVisible=function(self) return self.visible==true end,
    Show=function(self) self.visible=true end,
    Hide=function(self) self.visible=false end,
    SetScript=function(self,k,f) self[k]=f end,
    SetText=function(self,t)
        self.text=t
        if rawget(self,"OnTextChanged") then self:OnTextChanged() end
    end,
    GetText=function(self) return self.text end,
    GetNumber=function(self) return tonumber(self.text) or 0 end,
    SetEnabled=function(self,v) self.enabled=v end,
    SetValue=function(self,v) self.value=v self:OnValueChanged(v) end,
    EnableMouse=function(self,v) self.mouse=v end,
    CreateFontString=function() return CreateFrame("Font") end,
    CreateTexture=function() return CreateFrame("Texture") end,
}
function CreateFrame(kind,name,parent,template)
    local f=setmetatable({text="",enabled=true},{__index=function(_,k) return methods[k] or noop end})
    if kind=="Frame" then panel=f shortcut=nil end
    if kind=="Slider" then slider=f end
    if name=="LeatherWatchToggleKey" then toggle=f return f end
    if name=="LeatherWatchBuyKey" then shortcut=f return f end
    if kind=="Button" and shortcut and not template then capture=f return f end
    if kind=="Button" then table.insert(template and buttons or rows,f) end
    if kind=="Font" then table.insert(labels,f) end
    if kind=="EditBox" then table.insert(fields,f) end
    return f
end
function GetTime() return now end
time=GetTime
function InCombatLockdown() return combat end
function GetMoney() return cash end
local function event(...) panel:OnEvent(...) end
local function click(text)
    for _,b in ipairs(buttons) do
        if b.text==text or (text=="一键购买" and b==buttons[#buttons]) then assert(b.enabled,text) b:OnClick("LeftButton") return end
    end
    error(text)
end
local results={}
for id=1,9 do
    results[id]={itemKey={itemID=id},minPrice=id*10,totalQuantity=300}
end
results[10]=results[2]
local start,confirm,cancel,block,qty,item=0,0,0,nil,nil,nil
C_AuctionHouse={
    IsThrottledMessageSystemReady=function() return true end,
    HasFullBrowseResults=function() return full end,
    RequestMoreBrowseResults=function() more=more+1 full=true end,
    GetBrowseResults=function() return results end,
    GetItemKeyInfo=function(key)
        if key.itemID==2 and missing then return nil end
        return {isCommodity=key.itemID~=1,itemName="材料"..key.itemID}
    end,
    StartCommoditiesPurchase=function(id,n)
        assert(buttons[#buttons].enabled)
        start,qty,item=start+1,n,id
        if block=="start" then event("ADDON_ACTION_BLOCKED","LeatherWatch","StartCommoditiesPurchase()") end
    end,
    ConfirmCommoditiesPurchase=function(id,n)
        assert(id==item and n==qty)
        confirm=confirm+1
        if block=="confirm" then event("ADDON_ACTION_BLOCKED","LeatherWatch","ConfirmCommoditiesPurchase()") end
    end,
    CancelCommoditiesPurchase=function() cancel=cancel+1 end,
}
local function loadAddon()
    buttons,fields,rows,labels={},{},{},{}
    dofile("AddOns/LeatherWatch/LeatherWatch.lua")
    event("AUCTION_HOUSE_SHOW")
end
local function quote(unit,total) event("COMMODITY_PRICE_UPDATED",unit,total) end
LeatherWatchLimit=815
loadAddon()
assert(fields[3].text=="8" and fields[4].text=="15")
assert(rows[1].entry.id==3)
missing=false now=1 panel:OnUpdate()
assert(rows[1].entry.id==2)
click("加载更多")
assert(more==1)
event("AUCTION_HOUSE_BROWSE_RESULTS_ADDED")
click(">")
assert(rows[2].entry.id==9 and not rawget(rows[3],"entry"))
panel:OnMouseWheel(1)
fields[1]:SetText("材料2")
assert(rows[1].entry.id==2 and not rawget(rows[2],"entry"))
rows[1]:OnClick()
click("一键购买")
assert(start==0)
fields[3]:SetText("8")
fields[4]:SetText("20")
fields[5]:SetText("3")
fields[8]:SetText("200")
click("加入收藏")
assert(LeatherWatchDB.keep==30000 and LeatherWatchDB.items[2].qty==200)
fields[8]:SetText("199")
click("保存修改")
event("AUCTION_HOUSE_CLOSED")
loadAddon()
assert(buttons[#buttons].text=="买入 材料2 × 199")
assert(fields[8].text=="199" and fields[5].text=="3")
click("我的收藏")
fields[1]:SetText("材料2")
rows[1]:OnClick()
assert(fields[4].text=="20")
fields[8]:SetText("200")
click("保存修改")
click("当前分类")
results={{itemKey={itemID=9},minPrice=10,totalQuantity=10}}
event("AUCTION_HOUSE_BROWSE_RESULTS_UPDATED")
assert(rows[1].entry.id==9)
click("一键购买")
buttons[#buttons]:OnClick()
rows[1]:OnClick()
assert(start==1 and qty==200 and item==2)
cash=189999
quote(800,160000)
assert(confirm==0 and cancel==1)
cash=190000
click("一键购买")
quote(800,160000)
quote(800,160000)
assert(confirm==1)
event("COMMODITY_PURCHASE_SUCCEEDED")
event("COMMODITY_PURCHASE_SUCCEEDED")
assert(LeatherWatchStats.item==2 and LeatherWatchStats.orders==1 and LeatherWatchStats.quantity==200)
assert(LeatherWatchStats.spent==160000 and LeatherWatchStats.pending==0 and LeatherWatchStats.skipped==1)
cash=300000
click("一键购买")
quote(820,164000)
click("一键购买")
quote(810,164000)
assert(cancel==3 and confirm==1)
click("仅查价")
quote(800,160000)
assert(cancel==4 and confirm==1)
assert(LeatherWatchStats.skipped==3 and LeatherWatchStats.requests==4)
block="start"
click("一键购买")
quote(800,160000)
assert(confirm==1 and LeatherWatchDiagnostic.phase=="request")
block="confirm"
click("一键购买")
quote(800,160000)
assert(confirm==2 and cancel==5)
block=nil
click("一键购买")
now=9
panel:OnUpdate()
quote(800,160000)
assert(confirm==2 and cancel==6)
assert(LeatherWatchStats.failed==3 and LeatherWatchStats.quantity==200)
fields[5]:SetText("0")
click("一键购买")
assert(start==8)
click("保存保留金")
click("一键购买")
event("AUCTION_HOUSE_CLOSED")
quote(800,160000)
assert(confirm==2 and cancel==7)
loadAddon()
click("我的收藏")
click("删除收藏")
now=14 panel:OnUpdate()
assert(LeatherWatchDB.items[2])
click("删除收藏")
click("确认删除")
assert(not LeatherWatchDB.items[2] and LeatherWatchDB.items[8170])
loadAddon()
click("我的收藏")
assert(rows[1].entry.id==8170 and not rawget(rows[2],"entry"))
rows[1]:OnClick()
local before=start
click("绑定热键")
capture:OnKeyDown("F8")
assert(not bound)
capture:OnKeyUp("F8")
assert(bound=="F8" and start==before)
click("绑定呼出键")
capture:OnKeyDown("F8")
capture:OnKeyUp("F8")
assert(bound=="F8" and not windowBound)
click("绑定呼出键")
capture:OnKeyDown("F7")
capture:OnKeyUp("F7")
assert(bound=="F8" and windowBound=="F7")
local stats=LeatherWatchStats
toggle:OnClick("LeftButton")
assert(not panel:IsVisible() and not bound and windowBound=="F7")
shortcut:OnClick()
assert(start==before)
toggle:OnClick("LeftButton")
assert(panel:IsVisible() and bound=="F8" and LeatherWatchStats==stats)
click("F8")
capture:OnKeyDown("F7")
capture:OnKeyUp("F7")
assert(bound=="F8" and windowBound=="F7")
focused=fields[3]
toggle:OnClick("LeftButton")
assert(panel:IsVisible())
shortcut:OnClick()
focused=nil
click("F8")
assert(not bound)
capture:OnKeyDown("ESCAPE")
assert(bound=="F8" and start==before)
click("F8")
ctrl=true
capture:OnKeyDown("LCTRL")
capture:OnKeyDown("F9")
ctrl=false
capture:OnKeyUp("F9")
assert(bound=="CTRL-F9")
event("AUCTION_HOUSE_CLOSED")
assert(not bound and not windowBound and not toggle:IsVisible())
shortcut:OnClick()
assert(start==before)
loadAddon()
assert(bound=="CTRL-F9" and windowBound=="F7" and toggle:IsVisible())
click("我的收藏")
rows[1]:OnClick()
shortcut:OnClick()
shortcut:OnClick()
assert(start==before+1 and item==8170 and qty==1)
toggle:OnClick("LeftButton")
assert(panel:IsVisible() and bound=="CTRL-F9")
quote(900,900)
assert(confirm==2)
click("CTRL-F9")
capture:OnMouseDown("Button4")
capture:OnMouseUp("Button4")
assert(bound=="BUTTON4")
combat=true
event("PLAYER_REGEN_DISABLED")
shortcut:OnClick()
event("AUCTION_HOUSE_CLOSED")
combat=false
event("PLAYER_REGEN_ENABLED")
assert(not bound and start==before+1)
event("AUCTION_HOUSE_SHOW")
assert(bound=="BUTTON4" and windowBound=="F7")
for _,b in ipairs(buttons) do
    if b.text=="呼出 F7" then b:OnClick("RightButton") end
end
assert(not windowBound and not LeatherWatchDB.windowKey and bound=="BUTTON4")
toggle:OnClick("LeftButton")
assert(not panel:IsVisible() and toggle:IsVisible())
toggle:OnClick("LeftButton")
assert(panel:IsVisible() and bound=="BUTTON4")
click("清除")
assert(not bound and not LeatherWatchDB.hotkey)
click("我的收藏")
rows[1]:OnClick()
assert(LeatherWatchStats.item==8170 and LeatherWatchStats.requests==0)
click("一键购买")
quote(800,800)
assert(LeatherWatchStats.pending==1)
now=now+11
panel:OnUpdate()
assert(LeatherWatchStats.pending==0 and LeatherWatchStats.unknown==1 and LeatherWatchStats.quantity==0)
assert(slider.value==10 and slider.mouse)
slider:SetValue(1)
click("一键购买")
quote(800,800)
assert(not slider.mouse)
event("COMMODITY_PURCHASE_SUCCEEDED")
assert(LeatherWatchStats.pending==1 and LeatherWatchStats.orders==1)
now=now+.99 panel:OnUpdate()
assert(LeatherWatchStats.pending==1)
now=now+.01 panel:OnUpdate()
assert(LeatherWatchStats.pending==0 and LeatherWatchStats.unknown==1)
event("COMMODITY_PURCHASE_FAILED")
assert(LeatherWatchStats.failed==1 and LeatherWatchStats.unknown==0)
slider:SetValue(0)
event("AUCTION_HOUSE_CLOSED")
loadAddon()
assert(slider.value==0)
click("我的收藏")
rows[1]:OnClick()
local n=confirm
click("一键购买")
quote(800,800)
assert(slider.mouse and LeatherWatchStats.pending==0)
click("一键购买")
event("COMMODITY_PURCHASE_SUCCEEDED")
quote(800,800)
assert(confirm==n+2 and LeatherWatchStats.orders==1)
click("一键购买")
event("COMMODITY_PURCHASE_FAILED")
quote(800,800)
assert(confirm==n+3 and LeatherWatchStats.failed==1)
cash=LeatherWatchDB.keep+1000
click("一键购买")
quote(800,800)
assert(confirm==n+3 and LeatherWatchStats.skipped==1)
cash=300000
click("一键购买")
quote(799,799)
event("COMMODITY_PURCHASE_SUCCEEDED")
event("COMMODITY_PURCHASE_FAILED")
assert(LeatherWatchStats.unknown==1 and LeatherWatchStats.unpriced==1 and LeatherWatchStats.unpricedQty==1)
assert(LeatherWatchStats.orders==1 and LeatherWatchStats.failed==2)
slider:SetValue(4)
click("一键购买")
quote(799,799)
event("COMMODITY_PURCHASE_SUCCEEDED")
assert(slider.mouse and LeatherWatchStats.orders==2)
slider:SetValue(0)
click("一键购买")
quote(800,800)
click("一键购买")
quote(799,799)
event("COMMODITY_PURCHASE_SUCCEEDED")
event("COMMODITY_PURCHASE_SUCCEEDED")
assert(LeatherWatchStats.orders==4 and LeatherWatchStats.spent==3198 and LeatherWatchStats.unpriced==1)
click("一键购买")
quote(798,798)
slider:SetValue(2)
click("一键购买")
quote(797,797)
event("COMMODITY_PURCHASE_FAILED")
assert(LeatherWatchStats.pending==1 and LeatherWatchStats.failed==3)
event("COMMODITY_PURCHASE_SUCCEEDED")
assert(LeatherWatchStats.pending==0 and LeatherWatchStats.unpriced==2 and LeatherWatchStats.unknown==2)
slider:SetValue(0)
click("一键购买")
quote(798,798)
fields[8]:SetText("2")
click("一键购买")
quote(797,1594)
event("COMMODITY_PURCHASE_SUCCEEDED")
event("COMMODITY_PURCHASE_FAILED")
assert(LeatherWatchStats.orders==4 and LeatherWatchStats.unpriced==2 and LeatherWatchStats.unknown==4)
print("LeatherWatch Lua 5.1 OK")
