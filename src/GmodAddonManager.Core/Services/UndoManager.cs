using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using GmodAddonManager.Core.Models;

namespace GmodAddonManager.Core.Services
{
    public class UndoManager
    {
        private readonly Stack<UndoAction> undoStack;
        private const int MaxUndoStackSize = 50;
        private readonly AsyncLocal<int> suppressRecordingDepth = new AsyncLocal<int>();
        
        public UndoManager()
        {
            undoStack = new Stack<UndoAction>();
        }
        
        /// <summary>
        /// Undo操作を記録
        /// </summary>
        public void RecordAction(UndoAction action)
        {
            if (IsRecordingSuppressed)
            {
                return;
            }

            undoStack.Push(action);
            
            // スタックサイズ制限
            while (undoStack.Count > MaxUndoStackSize)
            {
                var retainedActions = undoStack
                    .Take(MaxUndoStackSize)
                    .Reverse()
                    .ToList();
                undoStack.Clear();
                foreach (var item in retainedActions)
                {
                    undoStack.Push(item);
                }
            }
        }

        /// <summary>
        /// 指定した操作をUndoスタックの先頭に移動
        /// </summary>
        public IDisposable SuppressRecording()
        {
            var previousDepth = suppressRecordingDepth.Value;
            suppressRecordingDepth.Value = previousDepth + 1;
            return new RecordingSuppression(this, previousDepth);
        }

        private void EndSuppressRecording(int previousDepth)
        {
            suppressRecordingDepth.Value = previousDepth;
        }

        private bool IsRecordingSuppressed => suppressRecordingDepth.Value > 0;

        private sealed class RecordingSuppression : IDisposable
        {
            private UndoManager? owner;
            private readonly int previousDepth;

            public RecordingSuppression(UndoManager owner, int previousDepth)
            {
                this.owner = owner;
                this.previousDepth = previousDepth;
            }

            public void Dispose()
            {
                owner?.EndSuppressRecording(previousDepth);
                owner = null;
            }
        }

        /// <summary>
        /// Move the specified action to the top of the undo stack.
        /// </summary>
        public void MoveToTop(UndoAction? action)
        {
            if (action == null || undoStack.Count == 0)
            {
                return;
            }

            if (ReferenceEquals(undoStack.Peek(), action))
            {
                return;
            }

            var list = undoStack.ToList(); // 先頭が最新
            var removed = list.Remove(action);
            if (!removed)
            {
                var index = list.FindIndex(item => item.Id == action.Id);
                if (index < 0)
                {
                    return;
                }
                list.RemoveAt(index);
            }

            undoStack.Clear();
            for (int i = list.Count - 1; i >= 0; i--)
            {
                undoStack.Push(list[i]);
            }
            undoStack.Push(action);
        }
        
        /// <summary>
        /// 最後の操作を取得（削除はしない）
        /// </summary>
        public UndoAction? PeekLastAction()
        {
            if (undoStack.Count == 0)
            {
                return null;
            }

            var top = undoStack.Peek();
            return top.IsPendingRuntimeCommit ? null : top;
        }
        
        /// <summary>
        /// 最後の操作を取得して削除
        /// </summary>
        public UndoAction? PopLastAction()
        {
            if (undoStack.Count > 0 && !undoStack.Peek().IsPendingRuntimeCommit)
            {
                var action = undoStack.Pop();
                return action;
            }
            return null;
        }
        
        /// <summary>
        /// Undo可能な操作があるか
        /// </summary>
        public bool CanUndo => undoStack.Count > 0 && !undoStack.Peek().IsPendingRuntimeCommit;
        
        /// <summary>
        /// Undo履歴を取得
        /// </summary>
        public List<UndoAction> GetHistory(int count = 10)
        {
            return undoStack.Where(item => !item.IsPendingRuntimeCommit).Take(count).ToList();
        }
        
        /// <summary>
        /// 履歴をクリア
        /// </summary>
        public void Clear()
        {
            undoStack.Clear();
        }

        public bool ContainsAction(UndoAction? action)
        {
            if (action == null)
            {
                return false;
            }

            return undoStack.Any(item => ReferenceEquals(item, action));
        }

        public bool RemoveAction(UndoAction? action)
        {
            if (action == null)
            {
                return false;
            }

            var newestFirst = undoStack.ToList();
            var index = newestFirst.FindIndex(item =>
                ReferenceEquals(item, action) ||
                string.Equals(item.Id, action.Id, StringComparison.Ordinal));
            if (index < 0)
            {
                return false;
            }

            newestFirst.RemoveAt(index);
            RestoreHistory(newestFirst);
            return true;
        }

        public void RestoreHistory(IEnumerable<UndoAction>? newestFirst)
        {
            undoStack.Clear();
            if (newestFirst == null)
            {
                return;
            }

            foreach (var action in newestFirst.Reverse())
            {
                undoStack.Push(action);
            }
        }
    }
}
