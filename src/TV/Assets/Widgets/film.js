var WidgetMetadata = {
  id:"liuguang.film", title:"光影年表", version:"1.0.0", author:"流光影院",
  description:"沿着电影技术与叙事的变化找一部片。内置片单，不提供视频。",
  modules:[{id:"timeline",title:"电影的三次转身",type:"media_list",functionName:"timeline",params:[
    {name:"era",label:"主题",type:"enum",enumOptions:["镜头开始说话","色彩与时间","数字与想象"]}]}]
};
async function timeline({era}) {
  const films = [
    [["月球旅行记",1902,"梅里爱","看一次剪辑怎样把舞台变成太空。"],["福尔摩斯二世",1924,"巴斯特·基顿","银幕内外，追逐的人越过了画框。"],
     ["大都会",1927,"弗里茨·朗","城市的节拍来自机器，也来自人群。"],["城市之光",1931,"卓别林","没有对白，最后一场戏靠触觉讲完。"]],
    [["绿野仙踪",1939,"维克多·弗莱明","推门的一刻，色彩改变了世界。"],["罗生门",1950,"黑泽明","同一片树林容下几种互相矛盾的讲述。"],
     ["花样年华",2000,"王家卫","留意走廊里反复出现的光与脚步。"],["千与千寻",2001,"宫崎骏","一段安静的水上列车旅程。"]],
    [["侏罗纪公园",1993,"史蒂文·斯皮尔伯格","先看水杯，再看恐龙。"],["玩具总动员",1995,"约翰·拉塞特","从地板的高度看一间卧室。"],
     ["机器人总动员",2008,"安德鲁·斯坦顿","开场靠动作和环境音讲述孤独。"],["地心引力",2013,"阿方索·卡隆","没有地平线时，镜头怎样让人辨认方向。"]]
  ];
  return films[WidgetMetadata.modules[0].params[0].enumOptions.indexOf(era)]
    .map(([title,year,subTitle,description])=>({id:String(year),title,year,subTitle,description,mediaType:"movie"}));
}
