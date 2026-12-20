using System;
using System.Linq;
using System.Threading.Tasks;

namespace HexSwap
{
    internal class Demo : IClient
    {
        public int[] Heroes = {103,81,222,99,157,22,64,51,202,45,412};
        public Flow Session = new Flow {phase="ChampSelect", gameData=new GameData {queue=new QueueInfo {id=Flow.MayhemQueue}}};
        public ReadyCheck Check = new ReadyCheck {state="InProgress",playerResponse="None"};
        public virtual Task<Flow> GameFlow() { return Task.FromResult(Session); }
        public virtual Task<bool> CanCreateLobby() { return Task.FromResult(Session.phase == "None"); }
        public virtual Task CreateMayhemLobby()
        {
            Session = new Flow { phase = "Lobby", gameData = new GameData { queueId = Flow.MayhemQueue } };
            return Task.FromResult(true);
        }
        public virtual Task<Selection> Select()
        {
            return Task.FromResult(new Selection {
                timer=new SelectionTimer {phase="FINALIZATION"},
                localPlayerCellId=2, myTeam=new[] { 1, 2, Heroes[0], 3, 4 }
                    .Select((id, cell) => new Champion {cellId=cell, championId=id}).ToArray(),
                benchEnabled=true, benchChampions=Heroes.Skip(1).Select(id => new Champion {championId=id}).ToArray()
            });
        }
        public virtual Task Swap(int id)
        {
            int i = Array.IndexOf(Heroes,id);
            if (i <= 0) throw new InvalidOperationException();
            Heroes[i] = Heroes[0];
            Heroes[0] = id;
            return Task.FromResult(true);
        }
        public virtual Task<ReadyCheck> Ready() { return Task.FromResult(Check); }
        public virtual Task Accept() { return Task.FromResult(true); }
        public virtual Task PlayAgain()
        {
            Session.phase = "Lobby";
            return Task.FromResult(true);
        }
        public void Dispose() {}
    }
}
