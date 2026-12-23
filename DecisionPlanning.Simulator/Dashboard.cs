using System.Text.Json;

internal static class Dashboard
{
    public static void Write(string output, Scenario scenario, List<SampleDay> samples, Report report)
    {
        // The default encoder escapes HTML delimiters, including those in custom ids and labels.
        string payload = JsonSerializer.Serialize(new { scenario.Personas, samples, report });
        File.WriteAllText(Path.Combine(output, "index.html"), Template.Replace("__DATA__", payload));
    }

    private const string Template = """
        <!doctype html><html lang="zh-CN"><meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>每日决策 · 离线仿真</title>
        <style>
        *{box-sizing:border-box}body{margin:0;background:#f3f5f8;font:15px/1.65 system-ui,"Microsoft YaHei",sans-serif;color:#182e42}
        main{max-width:1140px;margin:auto;padding:32px 20px}h1,h2,p{margin:0}h1{font-size:28px}h2{font-size:18px;margin-bottom:10px}
        header,.head{display:flex;justify-content:space-between;align-items:center;flex-wrap:wrap;gap:15px}
        a{color:#146b68;margin-right:12px}small,p{color:#54687b}section,.metric{padding:20px;border-radius:14px;background:white;border:1px solid #dde5ec;min-width:0}
        .grid,#metrics{display:grid;gap:14px;margin:18px 0}.grid{grid-template-columns:2fr 3fr}#metrics{grid-template-columns:repeat(4,1fr)}
        strong{font-size:25px;display:block;font-variant-numeric:tabular-nums}select{padding:8px;border-radius:6px;border:1px solid #aac3cc;font:inherit;max-width:100%}
        .row{display:grid;grid-template-columns:7em 1fr 4.4em;align-items:center;gap:8px;margin-top:7px;font-size:14px}
        .row span:last-child{text-align:right;font-variant-numeric:tabular-nums}span,td{overflow-wrap:anywhere}
        .track{height:10px;background:#eef2f6;border-radius:5px;overflow:hidden}.fill{background:#19847b;height:100%}
        table{border-collapse:collapse;width:100%;text-align:left;margin-top:12px;font-size:14px}th,td{border-bottom:1px solid #e5eaf0;padding:6px 4px}
        th{font-weight:500;color:#586b80}#plan{margin:14px 0;background:#edf7f5;padding:12px;border-radius:6px}
        @media(max-width:740px){.grid{grid-template-columns:1fr}#metrics{grid-template-columns:1fr 1fr}main{padding:16px 10px}section,.metric{padding:14px}}
        </style>
        <main>
          <header><div><h1>每日决策 · 离线仿真</h1><p id="intro"></p></div>
          <nav><a href="scenario.json">仿真配置</a><a href="summary.json">统计数据</a><a href="first-persona.jsonl">首个画像日志</a></nav></header>
          <div id="metrics"></div>
          <section><h2>群体分布</h2><p id="group"></p><p id="rollover"></p></section>
          <div class="grid">
            <section><div class="head"><h2>人物画像</h2><select aria-label="选择人物" id="person"></select></div>
              <p id="traits"></p><br><h2>活动占比 · 全周期</h2><div id="bars"></div>
            </section>
            <section><h2 id="date"></h2><p id="energy"></p><p id="carry"></p><div id="plan"></div>
              <table><thead><tr><th>活动</th><th>分钟</th><th>调度</th><th>入选因素</th><th>结果</th></tr></thead><tbody id="steps"></tbody></table>
              <p id="end"></p>
            </section>
          </div>
          <small>统计单位为每次实际下发，含继续与恢复。条件熵只统计同一人物同一天的相邻决策。计划达成按各项计划分钟封顶计算。全部活动为模拟数据。</small>
        </main>
        <script type="application/json" id="data">__DATA__</script>
        <script>
        const {Personas,samples,report:r}=JSON.parse(document.getElementById('data').textContent), s=r.Statistics, el=id=>document.getElementById(id);
        function add(parent,tag,text,cls=''){const n=document.createElement(tag);n.textContent=text;n.className=cls;parent.append(n);return n}
        const pct=(x,y)=>y?(100*x/y).toFixed(1)+'%':'—', bits=n=>n.toFixed(3)+' bit';
        el('intro').textContent=r.Personas+' 个人物 · '+r.Days+' 天 · '+r.Activities+' 个模拟活动';
        for(const [label,value] of [['实际决策',s.Decisions.toLocaleString()],['活动覆盖',Object.keys(s.Counts).length+' / '+r.Activities],
          ['计划达成',pct(r.FulfilledMinutes,r.PlannedMinutes)],['时间使用',pct(r.SpentMinutes,r.BudgetMinutes)]]){
          let card=add(el('metrics'),'div','','metric');add(card,'small',label);add(card,'strong',value)}
        el('group').textContent='群体熵 '+bits(s.Entropy)+'　个体平均熵 '+bits(s.WithinPersona)+'　互信息 '+bits(s.MutualInformation)
          +'　一步条件熵 '+bits(s.ConditionalEntropy)+'　平均 JS 散度 '+bits(s.MeanPairwiseJs);
        const labels={Start:'开始',Continue:'继续',Resume:'恢复',interest:'兴趣',plan:'计划',goal:'目标',paused:'已暂停',
          Completed:'完成',Yielded:'可切换',budget_spent:'用完预算',no_eligible_activity:'暂无可选活动',required_unavailable:'必要活动受阻'};
        el('rollover').textContent='跨天保留 '+r.Carried+' 次　按策略取消 '+r.Cancelled+' 次　仿真结束时仍暂停 '+r.PausedAtEnd+' 项';
        Personas.forEach((p,i)=>add(el('person'),'option',p.Label||p.Id).value=i);
        function show(){
          const i=el('person').selectedIndex,p=Personas[i],d=samples[i],dist=s.Personas[p.Id];
          el('traits').textContent='耐心 '+p.Patience+'　好奇心 '+p.Curiosity+'　重复容忍 '+p.RepetitionTolerance+'　计划执行 '+p.PlanAdherence+'　个体熵 '+bits(dist.Entropy);
          el('bars').replaceChildren();
          for(const [id,n] of Object.entries(dist.Counts).sort((a,b)=>b[1]-a[1])){
            const row=add(el('bars'),'div','','row');add(row,'span',id);
            add(add(row,'div','','track'),'div','','fill').style.width=pct(n,dist.Decisions);add(row,'span',pct(n,dist.Decisions))}
          el('date').textContent=d.Date+' · 最后一日回放';
          el('energy').textContent='预算 '+d.Budget+' 分钟　心情 '+d.Mood+'　精力 '+d.InitialEnergy+' → '+d.FinalEnergy.toFixed(1);
          el('carry').textContent='跨天保留　'+(d.Carried.join('、')||'无')+'　跨天取消　'+(d.Cancelled.join('、')||'无');
          el('plan').textContent='计划（分钟）　'+(d.Plan.map(x=>x.Id+' '+x.Minutes).join(' · ')||'暂无计划');
          el('steps').replaceChildren();
          for(const step of d.Steps){const row=add(el('steps'),'tr','');add(row,'td',step.Id);add(row,'td',step.Minutes);
            for(const v of [step.Kind,step.Reason,step.Result])add(row,'td',labels[v]||v)}
          el('end').textContent='共 '+d.Steps.reduce((n,x)=>n+x.Minutes,0)+' 分钟 · '+(labels[d.EndReason]||d.EndReason);
        }
        el('person').onchange=show;show();
        </script></html>
        """;
}
