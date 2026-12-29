using System;
using System.Diagnostics;

namespace readboard
{
    internal sealed partial class SyncSessionCoordinator
    {
        // Owned by stateLock. Recognition snapshots publish immutable cell arrays; a marker
        // moving off an existing stone is not itself a changed intersection.
        private BoardCellState[] previousCells;
        private int previousWidth;
        private JournalConnection previousConnection;
        private long latestFrame;
        private JournalConnection pendingConnection;
        private long pendingId;
        private long pendingStart;

        private int ObserveCells(JournalConnection connection, long frame, BoardSnapshot board)
        {
            latestFrame = frame;
            if (!board.IsValid || board.BoardState == null)
                return -1;
            var cells = board.BoardState;
            int changes = -1;
            if (connection == previousConnection && previousWidth == board.Width && previousCells?.Length == cells.Length)
            {
                changes = 0;
                if (previousCells != cells)
                {
                    for (int i = 0; i < cells.Length; i++)
                        if (Stone(previousCells[i]) != Stone(cells[i]))
                            changes++;
                }
            }
            previousConnection = connection;
            previousWidth = board.Width;
            previousCells = cells;
            return changes;
        }

        private static BoardCellState Stone(BoardCellState cell) => cell switch
        {
            BoardCellState.BlackLastMove => BoardCellState.Black,
            BoardCellState.WhiteLastMove => BoardCellState.White,
            _ => cell
        };

        private void EmitRecordedBatch(OutboundBoardSnapshotBatch batch, RecognizedSyncSample sample)
        {
            JournalConnection connection = Journal;
            long number = connection == null ? 0 : sample?.Connection == connection ? sample.Number : connection.NextFrame();
            long start = Stopwatch.GetTimestamp();
            if (connection != null)
                connection.Sending = number;
            try
            {
                if (connection != null)
                    outboundProtocolDispatcher.SendLegacyLineWhileSynchronized(connection.Header(number));
                outboundBoardSnapshotEmitter.EmitWhileSynchronized(batch);
            }
            catch
            {
                connection?.Record(number, new SyncEvent(SyncStage.Dispatch, SyncOutcome.Exception, JournalConnection.Elapsed(start)));
                throw;
            }
            finally
            {
                if (connection != null)
                    connection.Sending = 0;
            }
            connection?.Record(number, new SyncEvent(SyncStage.Dispatch,
                !transport.IsConnected ? SyncOutcome.Disconnected : sample?.Stable == true ? SyncOutcome.StableSent : SyncOutcome.Sent,
                JournalConnection.Elapsed(start), Source: batch.LastMoveSource, Rebuild: batch.ShouldForceRebuild,
                Rows: batch.ProtocolLines.Count));
        }
    }
}
