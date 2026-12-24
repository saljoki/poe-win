// Loaded by the page only on a host that mounted the memory feature.
import { registerMemoryFeature } from '../../workspace.mjs';
import { createMemoryFeature } from './memory-ui.mjs';

registerMemoryFeature(createMemoryFeature());
