// SCRATCH CONTROL (not committed): workflow-runs with the run removed. Same callers, ramp and submit
// call, paced at the same six-second floor, so its submission rate is at least workflow-runs'. If submits
// are fast here and slow there, the slowness comes from running workflows, not from submitting itself.
import { GRACEFUL_STOP, callerForVu, load } from '../lib/config.js';
import { submitWorkflow, paceIteration } from '../lib/api.js';
import { CORRECTNESS, NO_THROTTLING, latency, thresholds } from '../lib/thresholds.js';

const level = load();

export const options = {
  scenarios: {
    workflow_submit_only: {
      executor: 'ramping-vus',
      startVUs: 0,
      stages: [
        { duration: '20s', target: level.rampTo },
        { duration: level.duration, target: level.rampTo },
        { duration: '20s', target: 0 },
      ],
      gracefulRampDown: '5m',
      gracefulStop: GRACEFUL_STOP,
    },
  },
  thresholds: thresholds(CORRECTNESS, NO_THROTTLING, latency(['submit-workflow'])),
};

export default function () {
  const iterationStarted = Date.now();
  submitWorkflow(callerForVu(__VU));
  paceIteration(iterationStarted, 6);
}
